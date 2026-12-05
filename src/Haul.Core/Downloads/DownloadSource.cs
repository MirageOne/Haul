using Haul.Core.Plugins.Mega;

namespace Haul.Core.Downloads;

/// <summary>
/// A site whose links can't be downloaded as they are: each run asks it for a fresh address (the ones it hands out
/// expire), and it may decode what arrives. MEGA, for one, gives a temporary address and encrypts its files with a
/// key that's part of the link. The link itself stays the download's address, so resuming asks afresh.
/// </summary>
public interface IDownloadSource
{
    bool CanHandle(Uri link);

    /// <summary>The file's name and size, for checking a link without downloading it.</summary>
    Task<SourceInfo> InspectAsync(HttpClient http, Uri link, CancellationToken cancellationToken);

    /// <summary>Where to download the file from right now, and how to decode it.</summary>
    Task<SourceTarget> OpenAsync(HttpClient http, Uri link, CancellationToken cancellationToken);
}

public sealed record SourceInfo(string FileName, long Size);

public sealed record SourceTarget(Uri DirectUrl, string FileName, long Size)
{
    /// <summary>Decodes each piece as it arrives, wherever it falls in the file.</summary>
    public IStreamDecoder? Decoder { get; init; }

    /// <summary>
    /// Checks the finished file: returns what it was checked against, or throws <see cref="InvalidDataException"/>
    /// when it doesn't match.
    /// </summary>
    public Func<string, IProgress<double>?, CancellationToken, Task<string>>? Verify { get; init; }
}

/// <summary>Turns downloaded bytes into the file's bytes in place, at any offset (so pieces can arrive in any order).</summary>
public interface IStreamDecoder
{
    void Decode(long offset, Span<byte> data);
}

/// <summary>A download source couldn't give the file; the message is shown to the user.</summary>
public class SourceException(string message, bool permanent, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Trying again later won't help (the file is gone, the link is wrong…).</summary>
    public bool Permanent { get; } = permanent;
}

public static class DownloadSources
{
    public static IReadOnlyList<IDownloadSource> BuiltIn { get; } = [new MegaSource(), new Plugins.OneDrive.OneDriveSource(), new Plugins.MediaFire.MediaFireSource(),
        new Plugins.FileHosts.PixelDrainSource(), new Plugins.FileHosts.PCloudSource(), new Plugins.FileHosts.YandexDiskSource()];

    public static IDownloadSource? For(Uri link, IReadOnlyList<IDownloadSource>? sources = null) =>
        (sources ?? BuiltIn).FirstOrDefault(s => s.CanHandle(link));
}
