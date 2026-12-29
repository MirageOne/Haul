using System.Text.Json.Serialization;

namespace Haul.Core.Downloads;

public enum DownloadStatus
{
    Queued,
    Connecting,
    Downloading,
    Paused,
    Verifying,
    Extracting,
    Completed,
    Failed,
}

/// <summary>A byte range of a download, fetched by its own connection.</summary>
public enum ExtractState
{
    /// <summary>Not an archive, or extraction is off.</summary>
    None,

    /// <summary>Waiting for the other parts of the set to finish downloading.</summary>
    Waiting,

    Extracting,
    Extracted,

    /// <summary>Encrypted, and none of the saved passwords opens it.</summary>
    NeedsPassword,

    Failed,
}

/// <summary>Where converting a finished video or song (with FFmpeg) stands.</summary>
public enum ConvertState
{
    None,

    /// <summary>Converting, or waiting for another conversion to finish.</summary>
    Converting,

    Converted,

    Failed,
}

/// <summary>Whether a finished download was checked against a checksum.</summary>
public enum VerifyState
{
    /// <summary>No checksum known for it (yet).</summary>
    None,

    Checking,

    Passed,

    /// <summary>The file doesn't match its checksum: it's probably damaged.</summary>
    Failed,
}

public sealed class DownloadSegment
{
    private long _downloaded;
    private long _end;

    public long Start { get; set; }

    /// <summary>Inclusive end offset, or -1 when the total size is unknown.</summary>
    public long End
    {
        get => Volatile.Read(ref _end);
        set => Volatile.Write(ref _end, value);
    }

    public long Downloaded
    {
        get => Volatile.Read(ref _downloaded);
        set => Volatile.Write(ref _downloaded, value);
    }

    [JsonIgnore]
    public long Position => Start + Downloaded;

    [JsonIgnore]
    public long Remaining => End < 0 ? -1 : Math.Max(0, End - Position + 1);

    [JsonIgnore]
    public bool IsComplete => End >= 0 && Position > End;

    internal void AddDownloaded(long count) => Interlocked.Add(ref _downloaded, count);
}

/// <summary>One file being downloaded. Shared between the engine (writer) and the UI (reader).</summary>
public sealed class DownloadItem
{
    private readonly Lock _segmentsGate = new();

    public Guid Id { get; init; } = Guid.NewGuid();

    public required string Url { get; set; }

    /// <summary>The URL after redirects; used for the transfer itself.</summary>
    public string? ResolvedUrl { get; set; }

    public required string FileName { get; set; }

    public required string Directory { get; set; }

    public string Package { get; set; } = "";

    /// <summary>Total size in bytes, or -1 when the server does not say.</summary>
    public long TotalBytes { get; set; } = -1;

    public bool SupportsRanges { get; set; }

    /// <summary>The version of the file the pieces so far belong to; null while unknown.</summary>
    public FileVersion? Version { get; set; }

    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;

    public string? Error { get; set; }

    public int Attempts { get; set; }

    /// <summary>Other links to the same file, tried in turn when <see cref="Url"/> fails.</summary>
    public List<string> Mirrors { get; set; } = [];

    /// <summary>Connections for this download; the setting's number when null.</summary>
    public int? MaxConnections { get; set; }

    private int? _speedLimitKBps;

    /// <summary>A speed limit of its own in KB/s, on top of the overall one; none when null.</summary>
    public int? SpeedLimitKBps
    {
        get => _speedLimitKBps;
        set
        {
            _speedLimitKBps = value is > 0 ? value : null;
            Limiter.BytesPerSecond = (_speedLimitKBps ?? 0) * 1024L;
        }
    }

    /// <summary>Whether to extract it when it finishes; the setting decides when null.</summary>
    public bool? Extract { get; set; }

    /// <summary>Holds this download to <see cref="SpeedLimitKBps"/>.</summary>
    [JsonIgnore]
    internal BandwidthLimiter Limiter { get; } = new();

    /// <summary>How many times this run moved on to a mirror; it gives up once every source was tried.</summary>
    [JsonIgnore]
    public int MirrorSwitches { get; set; }

    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.Now;

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Optional expected hash, "sha256:..." / "sha1:..." / "md5:...".</summary>
    public string? ExpectedHash { get; set; }

    /// <summary>The helper program that downloads it ("yt-dlp" for videos), or null for Haul's own downloader.</summary>
    public string? Handler { get; set; }

    /// <summary>The archive password to try first when extracting it (e.g. the one given with the links).</summary>
    [JsonIgnore]
    public string? Password { get; set; }

    /// <summary>How <see cref="Password"/> is saved: encrypted for the current Windows user.</summary>
    [JsonPropertyName("Password")]
    public string? ProtectedPassword
    {
        get => Archives.Secret.Protect(Password);
        set => Password = Archives.Secret.Unprotect(value);
    }

    /// <summary>Cookies from Haul's browser window, when it handed this download over.</summary>
    [JsonIgnore]
    public List<SessionCookie>? Cookies { get; set; }

    /// <summary>How <see cref="Cookies"/> are saved: encrypted for the current Windows user, like the password.</summary>
    [JsonPropertyName("Cookies")]
    public string? ProtectedCookies
    {
        get => Archives.Secret.Protect(BrowserSession.Serialize(Cookies));
        set => Cookies = BrowserSession.Deserialize(Archives.Secret.Unprotect(value));
    }

    /// <summary>The page the download was started from, sent as its referrer; only for downloads from Haul's browser window.</summary>
    public string? Referrer { get; set; }

    /// <summary>True when it carries a browser window's session on.</summary>
    [JsonIgnore]
    public bool HasSession => Cookies is { Count: > 0 } || Referrer is not null;

    public List<DownloadSegment> Segments { get; set; } = [];

    /// <summary>Decodes what arrives (MEGA decrypts); set each run by the link's download source, never saved.</summary>
    internal IStreamDecoder? Decoder { get; set; }

    /// <summary>The download source's check of the finished file; set each run, never saved.</summary>
    internal Func<string, IProgress<double>?, CancellationToken, Task<string>>? SourceCheck { get; set; }

    /// <summary>Where unpacking this archive (or the set of parts it belongs to) stands.</summary>
    public ExtractState Extraction { get; set; }

    /// <summary>Why extraction failed or is on hold.</summary>
    public string? ExtractMessage { get; set; }

    /// <summary>The extracted file or folder.</summary>
    public string? ExtractedTo { get; set; }

    /// <summary>Where converting the finished file stands.</summary>
    public ConvertState Conversion { get; set; }

    /// <summary>Why converting failed, or what it did.</summary>
    public string? ConvertMessage { get; set; }

    /// <summary>The converted copy (when the original was kept).</summary>
    public string? ConvertedTo { get; set; }

    /// <summary>0..1 while <see cref="Conversion"/> is <see cref="ConvertState.Converting"/>.</summary>
    [JsonIgnore]
    public double ConvertProgress { get; internal set; }

    /// <summary>Whether the finished file matched its checksum (from the site or a checksum file).</summary>
    public VerifyState Verification { get; set; }

    /// <summary>What it was checked against, or why it failed.</summary>
    public string? VerifyMessage { get; set; }

    /// <summary>0..1 while <see cref="Verification"/> is <see cref="VerifyState.Checking"/>.</summary>
    [JsonIgnore]
    public double VerifyProgress { get; internal set; }

    /// <summary>0..1 while <see cref="Extraction"/> is <see cref="ExtractState.Extracting"/>.</summary>
    [JsonIgnore]
    public double ExtractProgress { get; internal set; }

    /// <summary>Current transfer speed in bytes/s, updated about once a second.</summary>
    [JsonIgnore]
    public double BytesPerSecond { get; internal set; }

    [JsonIgnore]
    public int ActiveConnections => _activeConnections;

    [JsonIgnore]
    internal int _activeConnections;

    [JsonIgnore]
    public string FullPath => Path.Combine(Directory, FileName);

    [JsonIgnore]
    public string PartPath => FullPath + ".haulpart";

    [JsonIgnore]
    public long ReceivedBytes
    {
        get
        {
            lock (_segmentsGate)
            {
                long sum = 0;
                foreach (var s in Segments)
                {
                    sum += s.Downloaded;
                }
                return sum;
            }
        }
    }

    /// <summary>0..1, or null when the size is unknown.</summary>
    [JsonIgnore]
    public double? Progress => Status == DownloadStatus.Completed
        ? 1
        : TotalBytes > 0 ? Math.Clamp((double)ReceivedBytes / TotalBytes, 0, 1) : null;

    [JsonIgnore]
    public TimeSpan? Remaining => TotalBytes > 0 && BytesPerSecond > 1
        ? TimeSpan.FromSeconds((TotalBytes - ReceivedBytes) / BytesPerSecond)
        : null;

    [JsonIgnore]
    public bool IsActive => Status is DownloadStatus.Connecting or DownloadStatus.Downloading
        or DownloadStatus.Verifying or DownloadStatus.Extracting;

    [JsonIgnore]
    public bool IsFinished => Status is DownloadStatus.Completed;

    internal Lock SegmentsGate => _segmentsGate;

    internal DownloadSegment[] SnapshotSegments()
    {
        lock (_segmentsGate)
        {
            return [.. Segments];
        }
    }

    internal void ResetProgress()
    {
        lock (_segmentsGate)
        {
            Segments.Clear();
            Version = null;
        }
    }
}
