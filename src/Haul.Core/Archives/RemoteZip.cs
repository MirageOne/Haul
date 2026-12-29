using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Haul.Core.Downloads;
using Haul.Core.Links;

namespace Haul.Core.Archives;

/// <summary>A file inside a ZIP.</summary>
public sealed record ZipItem(string Path, long Size, long Packed, DateTimeOffset Modified, bool Encrypted);

/// <summary>A folder inside a ZIP, with everything below it.</summary>
public sealed class ZipFolder(string name)
{
    public string Name { get; } = name;

    public SortedDictionary<string, ZipFolder> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<ZipItem> Files { get; } = [];

    /// <summary>The unpacked size of everything in it.</summary>
    public long Size { get; private set; }

    public static ZipFolder Build(IEnumerable<ZipItem> items)
    {
        var root = new ZipFolder("");
        foreach (var item in items.OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase))
        {
            var folder = root;
            folder.Size += item.Size;
            foreach (var part in item.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).SkipLast(1))
            {
                if (!folder.Folders.TryGetValue(part, out var next))
                {
                    folder.Folders[part] = next = new ZipFolder(part);
                }
                folder = next;
                folder.Size += item.Size;
            }
            folder.Files.Add(item);
        }
        return root;
    }
}

/// <summary>Why a ZIP can't be looked into; the message is shown to the user.</summary>
public sealed class ZipPreviewException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Lists what's in a ZIP on a server by reading only its table of contents (at its end), not the whole file.</summary>
public static class RemoteZip
{
    /// <summary>A table of contents bigger than this isn't worth the download.</summary>
    private const long MaxFetched = 64 << 20;

    public static bool CanPreview(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() is ".zip" or ".cbz";

    /// <exception cref="ZipPreviewException">It can't be listed, with the reason.</exception>
    public static Task<IReadOnlyList<ZipItem>> ListAsync(HttpClient http, Uri link, CancellationToken cancellationToken,
        IReadOnlyList<IDownloadSource>? sources = null) => Task.Run(async () =>
    {
        try
        {
            var (address, size, decoder) = await OpenAsync(http, link, sources, cancellationToken).ConfigureAwait(false);
            using var stream = new RangeStream(http, address, size, decoder, cancellationToken);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            return (IReadOnlyList<ZipItem>)[.. zip.Entries
                .Where(e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\'))
                .Select(e => new ZipItem(e.FullName.Replace('\\', '/'), e.Length, e.CompressedLength, e.LastWriteTime, e.IsEncrypted))];
        }
        catch (InvalidDataException ex)
        {
            throw new ZipPreviewException("This isn't a ZIP Haul can read, or it's one part of a set.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ZipPreviewException("The site didn't let Haul read the file: " + ex.Message, ex);
        }
        catch (SourceException ex)
        {
            throw new ZipPreviewException(ex.Message, ex);
        }
    }, cancellationToken);

    private static async Task<(Uri Address, long Size, IStreamDecoder? Decoder)> OpenAsync(HttpClient http, Uri link,
        IReadOnlyList<IDownloadSource>? sources, CancellationToken cancellationToken)
    {
        if (DownloadSources.For(link, sources) is { } source)
        {
            var target = await source.OpenAsync(http, link, cancellationToken).ConfigureAwait(false);
            return (target.DirectUrl, target.Size, target.Decoder);
        }

        var probe = await LinkProbe.ProbeAsync(http, link, cancellationToken).ConfigureAwait(false);
        return probe.SupportsRanges
            ? (probe.FinalUri, probe.Size, null)
            : throw new ZipPreviewException("This site only sends the file from its start, and a ZIP's table of contents is at its end. Download it to look inside.");
    }

    /// <summary>A file on a server as a seekable stream: reads fetch the blocks they need, and keep them.</summary>
    private sealed class RangeStream(HttpClient http, Uri address, long length, IStreamDecoder? decoder, CancellationToken cancellationToken) : Stream
    {
        private const int BlockSize = 256 * 1024;
        private readonly Dictionary<long, byte[]> _blocks = [];
        private long _fetched;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (Position >= length || buffer.Length == 0)
            {
                return 0;
            }
            var block = Block(Position / BlockSize);
            var at = (int)(Position % BlockSize);
            var count = Math.Min(buffer.Length, block.Length - at);
            block.AsSpan(at, count).CopyTo(buffer);
            Position += count;
            return count;
        }

        // ZipArchive reads synchronously; this runs on a worker thread, where waiting is fine.
        private byte[] Block(long index)
        {
            if (!_blocks.TryGetValue(index, out var block))
            {
                _blocks[index] = block = FetchAsync(index * BlockSize).GetAwaiter().GetResult();
            }
            return block;
        }

        private async Task<byte[]> FetchAsync(long start)
        {
            var data = new byte[Math.Min(BlockSize, length - start)];
            if ((_fetched += data.Length) > MaxFetched)
            {
                throw new ZipPreviewException("This ZIP holds too many files to list before downloading it.");
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Range = new RangeHeaderValue(start, start + data.Length - 1);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.PartialContent && start > 0)
            {
                throw new IOException("It sent the whole file instead of a part.");
            }
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await body.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            decoder?.Decode(start, data);
            return data;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => length + offset,
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
