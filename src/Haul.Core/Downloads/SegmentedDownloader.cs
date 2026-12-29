using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Haul.Core.Links;
using Haul.Core.Util;
using Microsoft.Win32.SafeHandles;

namespace Haul.Core.Downloads;

public sealed record DownloadOptions
{
    /// <summary>Most connections used for one file.</summary>
    public int MaxConnections { get; init; } = 8;

    /// <summary>A file is not split into pieces smaller than this.</summary>
    public long MinSegmentSize { get; init; } = 1024 * 1024;

    /// <summary>Retries for one connection before the whole download fails.</summary>
    public int RetriesPerConnection { get; init; } = 5;

    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public int BufferSize { get; init; } = 128 * 1024;
}

/// <summary>The server or the network refused for a reason that retrying later will not fix.</summary>
public sealed class PermanentDownloadException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Downloads one file over several parallel connections into a ".haulpart" file, resumable from the
/// saved segment table. Idle connections split the largest remaining piece, so a file keeps every
/// connection busy until the end instead of waiting on its slowest piece.
/// </summary>
public sealed class SegmentedDownloader(HttpClient http, BandwidthLimiter limiter, IReadOnlyList<IDownloadSource>? sources = null)
{
    private sealed class RangeNotHonoredException : Exception;

    /// <summary>The server has another version of the file now than the one the pieces so far are from.</summary>
    private sealed class FileChangedException : Exception;

    /// <summary>The server is limiting connections (429 / 503).</summary>
    private sealed class ServerBusyException(TimeSpan? retryAfter) : HttpRequestException("The server is busy or limiting connections.")
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    private readonly HttpClient _shared = http;

    /// <summary>The client each running download uses: the shared one, or one carrying its browser session.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, HttpClient> _clients = new();

    private HttpClient ClientFor(DownloadItem item) => _clients.TryGetValue(item.Id, out var client) ? client : _shared;

    public async Task RunAsync(DownloadItem item, DownloadOptions options, CancellationToken cancellationToken)
    {
        if (!item.HasSession)
        {
            await RunCoreAsync(item, options, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var session = BrowserSession.CreateClient(item.Cookies ?? [], item.Referrer);
        _clients[item.Id] = session;
        try
        {
            await RunCoreAsync(item, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _clients.TryRemove(item.Id, out _);
        }
    }

    private async Task RunCoreAsync(DownloadItem item, DownloadOptions options, CancellationToken cancellationToken)
    {
        item.Status = DownloadStatus.Connecting;
        item.Error = null;
        Directory.CreateDirectory(item.Directory);

        var resuming = item.Segments.Count > 0 && File.Exists(item.PartPath);
        if (!resuming)
        {
            item.ResetProgress();
            await ProbeAsync(item, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Ask again: redirects often lead to signed links that expire, and the file may have changed.
            var knownSize = item.TotalBytes;
            var knownVersion = item.Version;
            await ProbeAsync(item, cancellationToken).ConfigureAwait(false);
            var version = item.Version;
            if (!item.SupportsRanges || item.TotalBytes != knownSize
                || knownVersion is not null && version is not null && version.DiffersFrom(knownVersion))
            {
                // Nothing to resume from: the server can only send the file from the start, or it is a different file now.
                item.ResetProgress();
            }
            item.Version = version ?? (item.Segments.Count > 0 ? knownVersion : null);
        }

        var changes = 0;
        while (true)
        {
            try
            {
                await TransferAsync(item, options, cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (RangeNotHonoredException)
            {
                // The server claimed range support but sent the whole file: fall back to one connection.
                item.SupportsRanges = false;
                item.ResetProgress();
            }
            catch (FileChangedException)
            {
                // Replaced on the server while it was downloading: get the new one from the start. If that keeps
                // happening, one connection gets it in one go, so no two versions can mix.
                item.ResetProgress();
                await ProbeAsync(item, cancellationToken).ConfigureAwait(false);
                if (++changes > 1)
                {
                    item.SupportsRanges = false;
                }
            }
        }

        if (item.SourceCheck is { } check)
        {
            item.Status = DownloadStatus.Verifying;
            await VerifySourceAsync(item, check, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(item.ExpectedHash))
        {
            item.Status = DownloadStatus.Verifying;
            await VerifyHashAsync(item, cancellationToken).ConfigureAwait(false);
        }

        InternetMark.Set(item.PartPath, item.Url, item.Referrer);

        // The part file becomes the real file; never overwrite something the user already has.
        var finalName = File.Exists(item.FullPath) ? FileNames.MakeUnique(item.Directory, item.FileName) : item.FileName;
        File.Move(item.PartPath, Path.Combine(item.Directory, finalName));
        item.FileName = finalName;
    }

    private async Task ProbeAsync(DownloadItem item, CancellationToken cancellationToken)
    {
        var link = new Uri(item.Url);
        item.Decoder = null;
        item.SourceCheck = null;
        if (DownloadSources.For(link, sources) is { } source)
        {
            // A fresh address every run (the site's expire), and how to decode what comes from it.
            SourceTarget target;
            try
            {
                target = await source.OpenAsync(ClientFor(item), link, cancellationToken).ConfigureAwait(false);
            }
            catch (SourceException ex)
            {
                throw ex.Permanent ? new PermanentDownloadException(ex.Message, ex) : new IOException(ex.Message, ex);
            }

            item.ResolvedUrl = target.DirectUrl.AbsoluteUri;
            item.TotalBytes = target.Size;
            item.SupportsRanges = target.Size > 0;
            item.Decoder = target.Decoder;
            item.SourceCheck = target.Verify;
            item.Version = null;
            return;
        }

        ProbeResult probe;
        try
        {
            probe = await LinkProbe.ProbeAsync(ClientFor(item), new Uri(item.Url), cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (IsPermanent(ex.StatusCode))
        {
            throw new PermanentDownloadException(DescribeStatus(ex.StatusCode), ex);
        }

        item.ResolvedUrl = probe.FinalUri.AbsoluteUri;
        item.TotalBytes = probe.Size;
        item.SupportsRanges = probe.SupportsRanges;
        item.Version = probe.Version;
    }

    private async Task TransferAsync(DownloadItem item, DownloadOptions options, CancellationToken cancellationToken)
    {
        PlanSegments(item, options);

        using (var handle = File.OpenHandle(item.PartPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous))
        {
            if (item.TotalBytes >= 0 && RandomAccess.GetLength(handle) != item.TotalBytes)
            {
                RandomAccess.SetLength(handle, item.TotalBytes);
            }
            else if (item.TotalBytes < 0)
            {
                RandomAccess.SetLength(handle, 0);
            }

            item.Status = DownloadStatus.Downloading;

            if (item.TotalBytes != 0)
            {
                await RunWorkersAsync(item, handle, options, cancellationToken).ConfigureAwait(false);
            }

            if (item.TotalBytes >= 0 && item.ReceivedBytes < item.TotalBytes)
            {
                throw new IOException("The download ended before the whole file arrived.");
            }

            RandomAccess.FlushToDisk(handle);
        }
    }

    private static void PlanSegments(DownloadItem item, DownloadOptions options)
    {
        lock (item.SegmentsGate)
        {
            if (item.Segments.Count > 0)
            {
                return;
            }

            if (item.SupportsRanges && item.TotalBytes > 0)
            {
                var count = (int)Math.Clamp(item.TotalBytes / options.MinSegmentSize, 1, options.MaxConnections);
                var size = item.TotalBytes / count;
                for (var i = 0; i < count; i++)
                {
                    var start = i * size;
                    var end = i == count - 1 ? item.TotalBytes - 1 : start + size - 1;
                    item.Segments.Add(new DownloadSegment { Start = start, End = end });
                }
            }
            else
            {
                item.Segments.Add(new DownloadSegment { Start = 0, End = item.TotalBytes > 0 ? item.TotalBytes - 1 : -1 });
            }
        }
    }

    private async Task RunWorkersAsync(DownloadItem item, SafeFileHandle handle, DownloadOptions options, CancellationToken cancellationToken)
    {
        using var failFast = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var claimed = new HashSet<DownloadSegment>();
        Exception? firstError = null;

        var connections = item.SupportsRanges ? Math.Max(1, options.MaxConnections) : 1;
        var workers = Enumerable.Range(0, connections).Select(_ => Task.Run(async () =>
        {
            try
            {
                while (TryClaim(item, claimed, options, out var segment))
                {
                    if (!await FetchSegmentAsync(item, segment, handle, options, failFast.Token).ConfigureAwait(false))
                    {
                        // The server limits connections: hand the piece back to the connections that work
                        // and close this one for good.
                        lock (item.SegmentsGate)
                        {
                            claimed.Remove(segment);
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref firstError, ex, null) is null)
                {
                    await failFast.CancelAsync().ConfigureAwait(false);
                }
            }
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(workers).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (firstError is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstError);
        }
    }

    /// <summary>Picks unfinished work: an unclaimed piece, or else half of the biggest piece in progress.</summary>
    private static bool TryClaim(DownloadItem item, HashSet<DownloadSegment> claimed, DownloadOptions options, out DownloadSegment segment)
    {
        lock (item.SegmentsGate)
        {
            foreach (var s in item.Segments)
            {
                if (!s.IsComplete && !claimed.Contains(s) && !(s.End < 0 && claimed.Count > 0))
                {
                    claimed.Add(s);
                    segment = s;
                    return true;
                }
            }

            if (item.SupportsRanges)
            {
                var biggest = item.Segments.Where(s => !s.IsComplete && s.End >= 0).MaxBy(s => s.Remaining);
                if (biggest is not null && biggest.Remaining >= options.MinSegmentSize * 2)
                {
                    var splitAt = biggest.Position + (biggest.Remaining / 2);
                    segment = new DownloadSegment { Start = splitAt, End = biggest.End };
                    biggest.End = splitAt - 1;
                    item.Segments.Add(segment);
                    claimed.Add(segment);
                    return true;
                }
            }

            segment = null!;
            return false;
        }
    }

    /// <summary>Fetches a segment. Returns false when this connection should give way to the others.</summary>
    private async Task<bool> FetchSegmentAsync(DownloadItem item, DownloadSegment segment, SafeFileHandle handle, DownloadOptions options, CancellationToken cancellationToken)
    {
        var failures = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(options.BufferSize);
        try
        {
            while (!segment.IsComplete)
            {
                try
                {
                    var finished = await StreamSegmentAsync(item, segment, handle, buffer, options, cancellationToken).ConfigureAwait(false);
                    if (finished)
                    {
                        return true;
                    }

                    throw new IOException("The server closed the connection early.");
                }
                catch (ServerBusyException busy) when (!cancellationToken.IsCancellationRequested)
                {
                    if (item.ActiveConnections > 0)
                    {
                        return false;
                    }

                    // This is the only connection left, so it has to wait for the server.
                    if (++failures > options.RetriesPerConnection * 3)
                    {
                        throw;
                    }
                    var wait = busy.RetryAfter ?? TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures, 5))));
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsTransient(ex) && ++failures <= options.RetriesPerConnection)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, failures - 1))), cancellationToken).ConfigureAwait(false);
                    if (!item.SupportsRanges)
                    {
                        segment.Downloaded = 0;
                    }
                }
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Streams the rest of a segment. Returns true when the segment is done.</summary>
    private async Task<bool> StreamSegmentAsync(DownloadItem item, DownloadSegment segment, SafeFileHandle handle, byte[] buffer, DownloadOptions options, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, item.ResolvedUrl ?? item.Url);
        var start = segment.Position;
        if (item.SupportsRanges)
        {
            request.Headers.Range = new RangeHeaderValue(start, segment.End >= 0 ? segment.End : null);
        }

        using var response = await ClientFor(item).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (item.SupportsRanges && response.StatusCode == HttpStatusCode.OK && start > 0)
        {
            throw new RangeNotHonoredException();
        }

        if (item.SupportsRanges && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            throw new FileChangedException(); // the file is shorter now
        }

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var after = response.Headers.RetryAfter;
                throw new ServerBusyException(after?.Delta ?? (after?.Date - DateTimeOffset.UtcNow));
            }

            if (IsPermanent(response.StatusCode))
            {
                throw new PermanentDownloadException(DescribeStatus(response.StatusCode));
            }
            response.EnsureSuccessStatusCode();
        }

        CheckVersion(item, response);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Interlocked.Increment(ref item._activeConnections);
        try
        {
            while (true)
            {
                idle.CancelAfter(options.IdleTimeout);
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("The server stopped sending data.");
                }

                if (read == 0)
                {
                    if (segment.End < 0)
                    {
                        // Unknown size: the end of the stream is the end of the file.
                        segment.End = segment.Position - 1;
                        item.TotalBytes = segment.Position;
                        return true;
                    }
                    return segment.IsComplete;
                }

                // Another connection may have taken over the tail of this piece.
                int count;
                lock (item.SegmentsGate)
                {
                    count = segment.End < 0 ? read : (int)Math.Min(read, segment.End - segment.Position + 1);
                }

                if (count <= 0)
                {
                    return true;
                }

                await limiter.WaitAsync(count, cancellationToken).ConfigureAwait(false);
                await item.Limiter.WaitAsync(count, cancellationToken).ConfigureAwait(false);
                item.Decoder?.Decode(segment.Position, buffer.AsSpan(0, count));
                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, count), segment.Position, cancellationToken).ConfigureAwait(false);
                segment.AddDownloaded(count);

                if (segment.IsComplete)
                {
                    return true;
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref item._activeConnections);
        }
    }

    /// <summary>Makes sure a piece comes from the same version of the file as the others.</summary>
    private static void CheckVersion(DownloadItem item, HttpResponseMessage response)
    {
        // Without ranges the file comes in one go; and a site's own check of the finished file is surer than this one.
        if (!item.SupportsRanges || item.SourceCheck is not null)
        {
            return;
        }

        if (response.Content.Headers.ContentRange?.Length is { } length && length != item.TotalBytes)
        {
            throw new FileChangedException();
        }

        if (FileVersion.From(response) is not { } version)
        {
            return;
        }
        lock (item.SegmentsGate)
        {
            item.Version ??= version;
            if (version.DiffersFrom(item.Version))
            {
                throw new FileChangedException();
            }
        }
    }

    private static async Task VerifyHashAsync(DownloadItem item, CancellationToken cancellationToken)
    {
        var (algorithm, expected) = Checksums.FileHash.Split(item.ExpectedHash!);
        var name = Checksums.ChecksumFile.Display(algorithm);
        var progress = new Progress(p => item.VerifyProgress = p);
        var actual = await Checksums.FileHash.ComputeAsync(item.PartPath, algorithm, progress, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            item.Verification = VerifyState.Failed;
            item.VerifyMessage = $"The file's {name} checksum doesn't match the site's. It may be damaged.";
            throw new PermanentDownloadException(item.VerifyMessage);
        }

        item.Verification = VerifyState.Passed;
        item.VerifyMessage = $"{name} matches the site's checksum";
    }

    private static async Task VerifySourceAsync(DownloadItem item, Func<string, IProgress<double>?, CancellationToken, Task<string>> check,
        CancellationToken cancellationToken)
    {
        try
        {
            item.VerifyMessage = await check(item.PartPath, new Progress(p => item.VerifyProgress = p), cancellationToken).ConfigureAwait(false);
            item.Verification = VerifyState.Passed;
        }
        catch (InvalidDataException ex)
        {
            item.Verification = VerifyState.Failed;
            item.VerifyMessage = ex.Message;
            throw new PermanentDownloadException(ex.Message, ex);
        }
    }

    private sealed class Progress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    internal static bool IsTransient(Exception ex) => ex switch
    {
        PermanentDownloadException or RangeNotHonoredException => false,
        HttpRequestException h => h.StatusCode is null || !IsPermanent(h.StatusCode),
        IOException or TimeoutException => true,
        _ => false,
    };

    private static bool IsPermanent(HttpStatusCode? status) => status is HttpStatusCode.NotFound or HttpStatusCode.Gone
        or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest
        or HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnavailableForLegalReasons or (HttpStatusCode)509;

    private static string DescribeStatus(HttpStatusCode? status) => status switch
    {
        HttpStatusCode.NotFound or HttpStatusCode.Gone => "The file is no longer available (it was moved or deleted).",
        HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "The server refused access to this file. The link may have expired.",
        (HttpStatusCode)509 => "The site's download quota is used up for now. Try again later.",
        _ => $"The server refused the request ({(int?)status} {status}).",
    };
}
