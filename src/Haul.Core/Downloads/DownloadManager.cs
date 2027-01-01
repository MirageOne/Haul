using System.Net;
using Haul.Core.Archives;
using Haul.Core.Checksums;
using Haul.Core.Links;
using Haul.Core.Settings;
using Haul.Core.Util;
using Haul.Core.Video;

namespace Haul.Core.Downloads;

public sealed record DownloadRequest(string Url)
{
    public string? FileName { get; init; }

    /// <summary>Folder to save into; the settings' download folder when null.</summary>
    public string? Directory { get; init; }

    public string Package { get; init; } = "";

    public long Size { get; init; } = -1;

    public bool SupportsRanges { get; init; }

    public string? ResolvedUrl { get; init; }

    public string? ExpectedHash { get; init; }

    /// <summary>The helper program that downloads it ("yt-dlp"), or null for Haul's own downloader.</summary>
    public string? Handler { get; init; }

    /// <summary>A folder inside the package's folder to save it in ("Photos/2024"), from a shared folder's layout.</summary>
    public string? Subfolder { get; init; }

    /// <summary>The archive password to try first when extracting it.</summary>
    public string? Password { get; init; }

    /// <summary>Other links to the same file, used when <see cref="Url"/> fails.</summary>
    public IReadOnlyList<string> Mirrors { get; init; } = [];

    public bool Start { get; init; } = true;

    /// <summary>
    /// A browser was downloading it. Firefox keeps the name with an empty file, which goes when it lets go of the
    /// download, so that one doesn't make this "name (2)".
    /// </summary>
    public bool FromBrowser { get; init; }

    /// <summary>Cookies from Haul's browser window, for a download it handed over.</summary>
    public IReadOnlyList<SessionCookie>? Cookies { get; init; }

    /// <summary>The page in Haul's browser window the download started from.</summary>
    public string? Referrer { get; init; }
}

/// <summary>
/// The download queue: runs up to N downloads at once, retries failures, saves progress so it
/// resumes after a restart, and post-processes finished files.
/// </summary>
public sealed class DownloadManager : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly List<DownloadItem> _items = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _running = [];
    private readonly Dictionary<Guid, long> _lastReceived = [];
    private readonly HttpClient _http;
    private readonly IReadOnlyList<IDownloadSource>? _sources;
    private readonly SegmentedDownloader _downloader;
    private readonly DownloadStore _store;
    private readonly Func<HaulSettings> _settings;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _ticker;
    private volatile bool _dirty;

    /// <summary>An archive being extracted or waiting its turn: its parts, and what stops it.</summary>
    private sealed record Extraction(IReadOnlyList<DownloadItem> Parts, CancellationTokenSource Stop);

    private readonly Dictionary<string, Extraction> _extracting = [];

    /// <summary>Finished downloads whose checks and extraction are still being set going.</summary>
    private readonly Dictionary<Guid, int> _settling = [];

    /// <summary>Marks a finished download as still being worked on; each step holds and releases it (under _gate).</summary>
    private void Hold(Guid id) => _settling[id] = _settling.GetValueOrDefault(id) + 1;

    private void Release(Guid id)
    {
        if (_settling.TryGetValue(id, out var count))
        {
            if (count <= 1)
            {
                _settling.Remove(id);
            }
            else
            {
                _settling[id] = count - 1;
            }
        }
    }
    private readonly SemaphoreSlim _extractGate = new(1, 1);
    private readonly SemaphoreSlim _convertGate = new(1, 1);

    /// <summary>Conversions running or waiting, to stop them (under _gate).</summary>
    private readonly Dictionary<Guid, CancellationTokenSource> _converting = [];

    public DownloadManager(HttpClient http, DownloadStore store, Func<HaulSettings> settings, PasswordStore? passwords = null,
        HistoryStore? history = null, IReadOnlyList<IDownloadSource>? sources = null)
    {
        _http = http;
        _sources = sources;
        _store = store;
        _settings = settings;
        Passwords = passwords ?? new PasswordStore(null);
        History = history ?? new HistoryStore(null);
        _downloader = new SegmentedDownloader(http, Limiter, sources);
        _ticker = TickAsync(_shutdown.Token);
    }

    public BandwidthLimiter Limiter { get; } = new();

    /// <summary>Helper programs that run some downloads instead of Haul's own downloader (yt-dlp for videos).</summary>
    public IReadOnlyList<IDownloadRunner> Runners { get; set; } = [];

    private IDownloadRunner? RunnerFor(DownloadItem item) =>
        item.Handler is null ? null : Runners.FirstOrDefault(r => r.CanRun(item));

    /// <summary>Deletes what an unfinished download left: Haul's part file, or a helper program's.</summary>
    private void DeletePartial(DownloadItem item)
    {
        TryDelete(item.PartPath);
        RunnerFor(item)?.DeletePartial(item);
    }

    /// <summary>Converts finished videos and songs with FFmpeg; null when Haul has no converter.</summary>
    public Converter? Converter { get; set; }

    /// <summary>Raised on a worker thread when a file was converted.</summary>
    public event EventHandler<DownloadItem>? Converted;

    /// <summary>Raised on a worker thread when converting a file failed.</summary>
    public event EventHandler<DownloadItem>? ConversionFailed;

    /// <summary>Passwords tried on encrypted archives.</summary>
    public PasswordStore Passwords { get; }

    /// <summary>Finished downloads, remembered after they leave the list.</summary>
    public HistoryStore History { get; }

    /// <summary>Raised on a worker thread when an archive (set) was extracted. The item is its first part.</summary>
    public event EventHandler<DownloadItem>? Extracted;

    /// <summary>Raised on a worker thread when an archive could not be extracted or needs a password.</summary>
    public event EventHandler<DownloadItem>? ExtractionFailed;

    /// <summary>Raised on a worker thread when items are added, removed or change status.</summary>
    public event EventHandler? ListChanged;

    /// <summary>Raised on a worker thread when a download finishes successfully.</summary>
    public event EventHandler<DownloadItem>? Completed;

    /// <summary>Raised on a worker thread when a download fails for good.</summary>
    public event EventHandler<DownloadItem>? Failed;

    public double TotalBytesPerSecond { get; private set; }

    public IReadOnlyList<DownloadItem> Items
    {
        get
        {
            lock (_gate)
            {
                return [.. _items];
            }
        }
    }

    public void Load()
    {
        var resume = _settings().ResumeOnStartup;
        var recheck = new List<DownloadItem>();
        lock (_gate)
        {
            foreach (var item in _store.Load())
            {
                if (item.Status == DownloadStatus.Extracting)
                {
                    // Saved by an older version mid-extraction: the download itself is done.
                    item.Status = DownloadStatus.Completed;
                    item.Extraction = ExtractState.Waiting;
                }
                else if (item.IsActive || item.Status == DownloadStatus.Queued)
                {
                    item.Status = resume ? DownloadStatus.Queued : DownloadStatus.Paused;
                }

                if (item.Extraction == ExtractState.Extracting)
                {
                    item.Extraction = ExtractState.Waiting; // interrupted: start over
                }
                if (item.Conversion == ConvertState.Converting)
                {
                    // Interrupted: what it had written goes, the original is untouched.
                    item.Conversion = ConvertState.None;
                    TryDelete(ConvertTemporary(item));
                }
                if (item.Verification == VerifyState.Checking)
                {
                    item.Verification = VerifyState.None; // interrupted: checked again below
                    recheck.Add(item);
                }
                _items.Add(item);
            }
        }

        Pump();
        foreach (var item in recheck)
        {
            CheckAgain(item);
        }
        ResumeWaitingExtractions();
    }

    public IReadOnlyList<DownloadItem> Add(IEnumerable<DownloadRequest> requests)
    {
        var settings = _settings();
        var added = new List<DownloadItem>();
        lock (_gate)
        {
            foreach (var request in requests)
            {
                if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
                {
                    continue;
                }

                var wanted = NameFor(request, uri);
                var directory = TargetDirectory(request, wanted, settings);
                var name = FileNames.MakeUnique(directory, wanted, IsPathTaken, ignoreEmpty: request.FromBrowser);

                var item = new DownloadItem
                {
                    Url = uri.AbsoluteUri,
                    ResolvedUrl = request.ResolvedUrl,
                    FileName = name,
                    Directory = directory,
                    Package = request.Package,
                    TotalBytes = request.Size,
                    SupportsRanges = request.SupportsRanges,
                    ExpectedHash = request.ExpectedHash,
                    Handler = request.Handler,
                    Password = string.IsNullOrEmpty(request.Password) ? null : request.Password,
                    Mirrors = CleanMirrors(uri.AbsoluteUri, [], request.Mirrors),
                    Cookies = request.Cookies is { Count: > 0 } cookies ? [.. cookies] : null,
                    Referrer = request.Referrer,
                    Status = request.Start ? DownloadStatus.Queued : DownloadStatus.Paused,
                };
                _items.Add(item);
                added.Add(item);
            }
        }

        MarkChanged();
        Pump();
        return added;
    }

    private static string TargetDirectory(DownloadRequest request, string name, HaulSettings settings)
    {
        var directory = request.Directory ?? settings.DownloadDirectory;
        // A folder chosen for it, or a shared folder's own layout, is left as it is.
        if (settings.SubfolderPerType && request.Directory is null && string.IsNullOrEmpty(request.Subfolder)
            && FileKinds.FolderFor(name) is { } kind)
        {
            directory = Path.Combine(directory, kind);
        }
        if (settings.SubfolderPerPackage && request.Directory is null && !string.IsNullOrWhiteSpace(request.Package))
        {
            directory = Path.Combine(directory, FileNames.Sanitize(request.Package));
        }

        // Each level made safe on its own, so a name can never lead out of the folder.
        foreach (var level in (request.Subfolder ?? "").Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (level.Trim('.', ' ').Length > 0)
            {
                directory = Path.Combine(directory, FileNames.Sanitize(level));
            }
        }
        return directory;
    }

    private static string NameFor(DownloadRequest request, Uri uri) =>
        FileNames.Sanitize(request.FileName ?? FileNames.FromUrl(uri), uri.Host);

    /// <summary>
    /// Whether <paramref name="request"/> would download something Haul already has: the same link (or the
    /// address it redirected to) in the list, a file of the same name and size in the list (a mirror), or a file
    /// of the same name and size already in the folder it would be saved to. Null when it's new.
    /// </summary>
    public Duplicate? FindDuplicate(DownloadRequest request)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var key = Duplicates.UrlKey(uri);
        var resolvedKey = Duplicates.UrlKey(request.ResolvedUrl);
        var name = NameFor(request, uri);
        static Duplicate Of(DownloadItem item) =>
            new(item.Status == DownloadStatus.Completed ? DuplicateKind.Downloaded : DuplicateKind.InList, item, item.FullPath);

        lock (_gate)
        {
            foreach (var item in _items)
            {
                var itemKey = Duplicates.UrlKey(item.Url);
                var itemResolved = Duplicates.UrlKey(item.ResolvedUrl);
                if (itemKey == key || (itemResolved is not null && itemResolved == key)
                    || (resolvedKey is not null && (itemKey == resolvedKey || itemResolved == resolvedKey))
                    || item.Mirrors.Any(m => Duplicates.UrlKey(m) is { } mirror && (mirror == key || mirror == resolvedKey)))
                {
                    return Of(item);
                }
            }

            // A name alone says little (setup.exe, download.zip), so a mirror only counts when the size matches too.
            if (request.Size > 0)
            {
                foreach (var item in _items)
                {
                    if (item.TotalBytes == request.Size && string.Equals(item.FileName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return Of(item);
                    }
                }
            }
        }

        if (_settings().KeepHistory && History.Find(request.Url, request.ResolvedUrl, name, request.Size) is { } entry)
        {
            return new Duplicate(DuplicateKind.DownloadedBefore, null, entry.FullPath, entry);
        }

        if (request.Size > 0)
        {
            var path = Path.Combine(TargetDirectory(request, name, _settings()), name);
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length == request.Size)
                {
                    return new Duplicate(DuplicateKind.OnDisk, null, path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Can't tell; treat it as new.
            }
        }

        return null;
    }

    public void Start(DownloadItem item)
    {
        lock (_gate)
        {
            if (item.Status is DownloadStatus.Paused or DownloadStatus.Failed)
            {
                item.Status = DownloadStatus.Queued;
                item.Error = null;
                item.Attempts = 0;
                item.Verification = VerifyState.None;
                item.VerifyMessage = null;
                item.MirrorSwitches = 0;
            }
        }

        MarkChanged();
        Pump();
    }

    /// <summary>
    /// Moves a failed download on to its next mirror; the failed link goes to the back of the list. Progress
    /// carries over when the mirror serves a file of the same size with ranges (checked when it starts).
    /// False once every source was tried in this run.
    /// </summary>
    private bool SwitchMirror(DownloadItem item)
    {
        lock (_gate)
        {
            if (item.Mirrors.Count == 0 || item.MirrorSwitches >= item.Mirrors.Count || !_items.Contains(item))
            {
                return false;
            }

            if (item.Verification == VerifyState.Failed)
            {
                // What arrived doesn't match the site's checksum: nothing of it is worth keeping.
                TryDelete(item.PartPath);
                item.ResetProgress();
                item.Verification = VerifyState.None;
                item.VerifyMessage = null;
            }

            var next = item.Mirrors[0];
            item.Mirrors.RemoveAt(0);
            item.Mirrors.Add(item.Url);
            item.Url = next;
            item.ResolvedUrl = null;
            item.Version = null; // another site's dates and tags say nothing about this one's
            item.MirrorSwitches++;
            item.Attempts = 0;
            item.Error = null;
            item.Status = DownloadStatus.Queued;
        }

        return true;
    }

    /// <summary>
    /// Gives an unfinished download a new address for the same file, for when its link has expired, and carries on
    /// from what it has. Returns why not, or null: the address is checked first, because starting from one that
    /// gives something else would throw the progress away.
    /// </summary>
    public async Task<string?> ChangeAddressAsync(DownloadItem item, Uri address, CancellationToken cancellationToken = default)
    {
        ProbeResult probe;
        try
        {
            using var session = item.HasSession ? BrowserSession.CreateClient(item.Cookies ?? [], item.Referrer) : null;
            probe = await LinkProbe.ProbeAsync(session ?? _http, address, cancellationToken, _sources).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status)
        {
            return $"That address doesn't work either: the site answered {(int)status}.";
        }
        catch (SourceException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return "Haul couldn't reach that address.";
        }

        if (item.TotalBytes > 0 && probe.Size != item.TotalBytes)
        {
            return probe.ContentType is "text/html"
                ? "That's a web page, not the file. Copy the address of the download itself."
                : probe.Size < 0
                    ? "Haul can't tell whether that's the same file: the site doesn't say how big it is."
                    : $"That's a different file: it's {FileNames.FormatBytes(probe.Size)}, not {FileNames.FormatBytes(item.TotalBytes)}.";
        }
        if (item.ReceivedBytes > 0 && !probe.SupportsRanges)
        {
            return "That site can only send the file from the start, so what's already downloaded would be lost.";
        }
        // Another site's dates and tags say nothing about this one's (the same goes for mirrors).
        var sameSite = Uri.TryCreate(item.Url, UriKind.Absolute, out var old) && old.Host.Equals(address.Host, StringComparison.OrdinalIgnoreCase);
        if (sameSite && probe.Version is { } version && item.Version is { } known && version.DiffersFrom(known))
        {
            return "That's another version of the file, so what's already downloaded doesn't fit it.";
        }

        Pause(item);
        await WaitStoppedAsync([item]).ConfigureAwait(false);
        lock (_gate)
        {
            if (!_items.Contains(item) || item.Status == DownloadStatus.Completed)
            {
                return "The download is already finished or was removed.";
            }
            item.Url = address.AbsoluteUri;
            item.ResolvedUrl = null;
            item.Version = sameSite ? item.Version : null;
            item.Mirrors = CleanMirrors(item.Url, [], item.Mirrors);
        }
        Start(item);
        MarkChanged();
        return null;
    }

    /// <summary>
    /// When a download handed over by a browser is one that failed here before (the same name and size), that one
    /// carries on from the new address instead of starting a second copy. Null when there's none.
    /// </summary>
    public DownloadItem? Revive(DownloadRequest request)
    {
        if (request.Size <= 0 || !request.SupportsRanges || !Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        DownloadItem? item;
        lock (_gate)
        {
            var name = NameFor(request, uri);
            item = _items.FirstOrDefault(i => i.Status == DownloadStatus.Failed && i.Handler is null && i.Verification != VerifyState.Failed
                && i.TotalBytes == request.Size && string.Equals(i.FileName, name, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                return null;
            }
            item.Url = uri.AbsoluteUri;
            item.ResolvedUrl = null;
            item.Cookies = request.Cookies is { Count: > 0 } cookies ? [.. cookies] : null;
            item.Referrer = request.Referrer;
        }
        Start(item);
        MarkChanged();
        return item;
    }

    private readonly Lock _takingOver = new();

    /// <summary>
    /// Adds a download a browser started, unless Haul has it: one that failed carries on, and one still in the
    /// list or finished a moment ago (a double click) isn't downloaded twice. Returns the download, or null when
    /// the browser has just finished saving the same file to the same folder itself.
    /// </summary>
    public DownloadItem? TakeOver(DownloadRequest request)
    {
        lock (_takingOver) // two clicks can arrive at once
        {
            if (Revive(request) is { } revived)
            {
                return revived;
            }

            var duplicate = FindDuplicate(request);
            if (duplicate is { Kind: DuplicateKind.InList, Item: { Status: not DownloadStatus.Failed } waiting })
            {
                return waiting;
            }
            if (duplicate is { Kind: DuplicateKind.Downloaded, Item: { } done } && DateTimeOffset.Now - done.CompletedAt < JustNow
                && (request.Size <= 0 || request.Size == done.TotalBytes) && (File.Exists(done.FullPath) || Path.Exists(done.ExtractedTo)))
            {
                return done;
            }
            if (Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) && NameFor(request, uri) is var name
                && IsJustSaved(Path.Combine(TargetDirectory(request, name, _settings()), name), request.Size))
            {
                return null;
            }
            return Add([request with { FromBrowser = true }]).FirstOrDefault();
        }
    }

    private static readonly TimeSpan JustNow = TimeSpan.FromMinutes(1);

    private static bool IsJustSaved(string path, long size)
    {
        try
        {
            var file = new FileInfo(path);
            return size > 0 && file.Exists && file.Length == size && DateTime.UtcNow - file.LastWriteTimeUtc < JustNow;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Lists what's in a ZIP that is still to be downloaded.</summary>
    /// <exception cref="ZipPreviewException">It can't be listed, with the reason.</exception>
    public async Task<IReadOnlyList<ZipItem>> ListZipAsync(DownloadItem item, CancellationToken cancellationToken)
    {
        using var session = item.HasSession ? BrowserSession.CreateClient(item.Cookies ?? [], item.Referrer) : null;
        return await RemoteZip.ListAsync(session ?? _http, new Uri(item.Url), cancellationToken, _sources).ConfigureAwait(false);
    }

    /// <summary>Adds other links to the same file. Returns how many were new.</summary>
    public int AddMirrors(DownloadItem item, IEnumerable<string> urls)
    {
        int added;
        lock (_gate)
        {
            var before = item.Mirrors.Count;
            item.Mirrors = CleanMirrors(item.Url, item.Mirrors, urls);
            added = item.Mirrors.Count - before;
        }

        if (added > 0)
        {
            MarkChanged();
        }
        return added;
    }

    /// <summary><paramref name="existing"/> plus the new valid http(s) links, without repeats or the main link.</summary>
    private static List<string> CleanMirrors(string url, IEnumerable<string> existing, IEnumerable<string> added)
    {
        var seen = new HashSet<string?> { Duplicates.UrlKey(url) };
        var result = new List<string>();
        foreach (var candidate in existing.Concat(added))
        {
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                && seen.Add(Duplicates.UrlKey(uri)))
            {
                result.Add(uri.AbsoluteUri);
            }
        }
        return result;
    }

    public void Pause(DownloadItem item)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (item.Status is DownloadStatus.Completed or DownloadStatus.Failed)
            {
                return;
            }

            item.Status = DownloadStatus.Paused;
            _running.TryGetValue(item.Id, out cts);
        }

        cts?.Cancel();
        MarkChanged();
    }

    public void StartAll()
    {
        foreach (var item in Items)
        {
            if (item.Status is DownloadStatus.Paused or DownloadStatus.Failed)
            {
                Start(item);
            }
        }
    }

    public void PauseAll()
    {
        foreach (var item in Items)
        {
            if (item.Status is DownloadStatus.Queued || item.IsActive)
            {
                Pause(item);
            }
        }
    }

    private volatile bool _held;

    /// <summary>Whether the queue is on hold: nothing starts, and what was running waits in the queue.</summary>
    public bool IsHeld => _held;

    /// <summary>
    /// Holds the queue or lets it go. Unlike pausing, a hold keeps downloads queued, so they carry on by
    /// themselves when it is lifted; downloads paused by hand stay paused.
    /// </summary>
    public void SetHold(bool held)
    {
        List<CancellationTokenSource> stop = [];
        lock (_gate)
        {
            if (_held == held)
            {
                return;
            }
            _held = held;
            if (held)
            {
                stop = [.. _running.Values];
            }
        }

        foreach (var cts in stop)
        {
            cts.Cancel();
        }

        MarkChanged();
        if (!held)
        {
            Pump();
        }
    }

    /// <summary>Puts downloads into the package <paramref name="name"/> (renaming a package, merging or splitting them).</summary>
    public void SetPackage(IEnumerable<DownloadItem> items, string name)
    {
        var package = name.Trim();
        lock (_gate)
        {
            foreach (var item in items)
            {
                item.Package = package;
            }
        }

        MarkChanged();
    }

    /// <summary>
    /// Moves downloads to another folder: finished files and their extracted output move along, unfinished
    /// ones continue there. Running downloads are paused for the move and then resumed.
    /// Returns a message for each item that could not be moved.
    /// </summary>
    public async Task<IReadOnlyList<string>> MoveAsync(IEnumerable<DownloadItem> items, string directory)
    {
        var target = Path.GetFullPath(directory);
        Directory.CreateDirectory(target);

        var toMove = items
            .Where(i => !string.Equals(Path.GetFullPath(i.Directory), target, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var problems = new List<string>();

        // Stop what is running so its part file is closed.
        var resume = new List<DownloadItem>();
        foreach (var item in toMove.Where(i => i.Status == DownloadStatus.Queued || i.IsActive))
        {
            resume.Add(item);
            Pause(item);
        }
        await WaitStoppedAsync(toMove).ConfigureAwait(false);

        var movedOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in toMove)
        {
            if (item.Extraction == ExtractState.Extracting)
            {
                problems.Add($"{item.FileName}: still extracting.");
                continue;
            }
            if (item.Conversion == ConvertState.Converting)
            {
                problems.Add($"{item.FileName}: still converting.");
                continue;
            }

            try
            {
                string name;
                lock (_gate)
                {
                    name = FileNames.MakeUnique(target, item.FileName, IsPathTaken);
                }

                var completed = item.Status == DownloadStatus.Completed;
                var source = completed ? item.FullPath : item.PartPath;
                var destination = Path.Combine(target, completed ? name : name + ".haulpart");
                if (File.Exists(source))
                {
                    File.Move(source, destination);
                }

                // The extracted result goes along if it sits next to the archive. The parts of a set share
                // one result, which moves once.
                if (item.ExtractedTo is { } output)
                {
                    if (movedOutputs.TryGetValue(output, out var moved))
                    {
                        item.ExtractedTo = moved;
                    }
                    else if (string.Equals(Path.GetDirectoryName(output), Path.GetFullPath(item.Directory), StringComparison.OrdinalIgnoreCase))
                    {
                        item.ExtractedTo = movedOutputs[output] = MoveOutput(output, target);
                    }
                }

                lock (_gate)
                {
                    item.FileName = name;
                    item.Directory = target;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{item.FileName}: {Describe(ex)}");
            }
        }

        foreach (var item in resume)
        {
            Start(item);
        }

        MarkChanged();
        return problems;
    }


    private static string MoveOutput(string output, string target)
    {
        if (File.Exists(output))
        {
            var dest = Path.Combine(target, FileNames.MakeUnique(target, Path.GetFileName(output)));
            File.Move(output, dest);
            return dest;
        }

        if (Directory.Exists(output))
        {
            var name = Path.GetFileName(output);
            var candidate = name;
            for (var i = 2; Path.Exists(Path.Combine(target, candidate)); i++)
            {
                candidate = $"{name} ({i})";
            }
            var dest = Path.Combine(target, candidate);
            if (string.Equals(Path.GetPathRoot(output), Path.GetPathRoot(dest), StringComparison.OrdinalIgnoreCase))
            {
                Directory.Move(output, dest);
            }
            else
            {
                CopyFolder(output, dest);
                Directory.Delete(output, recursive: true);
            }
            return dest;
        }

        return output; // already gone
    }

    private static void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
        foreach (var folder in Directory.EnumerateDirectories(source))
        {
            CopyFolder(folder, Path.Combine(destination, Path.GetFileName(folder)));
        }
    }

    private async Task WaitStoppedAsync(IReadOnlyCollection<DownloadItem> items)
    {
        for (var i = 0; i < 200; i++)
        {
            lock (_gate)
            {
                if (!items.Any(item => _running.ContainsKey(item.Id)))
                {
                    return;
                }
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes downloads from the list, and stops extracting or converting them. Unfinished part files are
    /// always deleted.
    /// </summary>
    public async Task RemoveAsync(IEnumerable<DownloadItem> items, bool deleteFiles)
    {
        var toRemove = items.ToList();
        lock (_gate)
        {
            foreach (var item in toRemove)
            {
                _items.Remove(item);
                if (_running.TryGetValue(item.Id, out var cts))
                {
                    cts.Cancel();
                }
                if (_converting.TryGetValue(item.Id, out var converting))
                {
                    converting.Cancel();
                }
                StopExtractingLocked(item);
            }
        }

        MarkChanged();

        // Wait for cancelled transfers and extractions to close their files.
        for (var i = 0; i < 100; i++)
        {
            lock (_gate)
            {
                if (!toRemove.Any(item => _running.ContainsKey(item.Id) || _extracting.Values.Any(e => e.Parts.Contains(item))))
                {
                    break;
                }
            }
            await Task.Delay(50).ConfigureAwait(false);
        }

        foreach (var item in toRemove)
        {
            DeletePartial(item);
            if (deleteFiles && item.Status == DownloadStatus.Completed)
            {
                TryDelete(item.FullPath);
            }
        }

        Pump();

        // A set waiting on a part that was just removed can go ahead with what is there.
        ResumeWaitingExtractions();
    }

    /// <summary>
    /// Takes finished downloads off the list. Ones still being checked, extracted or converted stay, so their
    /// progress and how it ends can be seen.
    /// </summary>
    public void ClearCompleted()
    {
        lock (_gate)
        {
            _items.RemoveAll(i => i.Status == DownloadStatus.Completed && !_settling.ContainsKey(i.Id));
        }

        MarkChanged();
    }

    /// <summary>Moves items to the front of the queue so they start next.</summary>
    public void Prioritize(IEnumerable<DownloadItem> items)
    {
        lock (_gate)
        {
            var list = items.ToList();
            _items.RemoveAll(list.Contains);
            _items.InsertRange(0, list);
        }

        MarkChanged();
        Pump();
    }

    public void ApplySettings()
    {
        Limiter.BytesPerSecond = _settings().SpeedLimitKBps * 1024L;
        Pump();
    }

    public void Save() => _store.Save(Items);

    private bool IsPathTaken(string fullPath)
    {
        // Called under _gate.
        return _items.Any(i => i.Status != DownloadStatus.Completed
            && string.Equals(i.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
    }

    private void Pump()
    {
        var settings = _settings();
        var toStart = new List<(DownloadItem Item, CancellationTokenSource Cts)>();
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || _held)
            {
                return;
            }

            var free = settings.MaxConcurrentDownloads - _running.Count;
            foreach (var item in _items)
            {
                if (free <= 0)
                {
                    break;
                }

                if (item.Status == DownloadStatus.Queued && !_running.ContainsKey(item.Id))
                {
                    var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    _running[item.Id] = cts;
                    item.Status = DownloadStatus.Connecting;
                    toStart.Add((item, cts));
                    free--;
                }
            }
        }

        foreach (var (item, cts) in toStart)
        {
            _ = Task.Run(() => RunAsync(item, cts));
        }

        if (toStart.Count > 0)
        {
            MarkChanged();
        }
    }

    private async Task RunAsync(DownloadItem item, CancellationTokenSource cts)
    {
        var settings = _settings();
        var options = new DownloadOptions { MaxConnections = item.MaxConnections ?? settings.ConnectionsPerDownload };
        try
        {
            item.Attempts++;
            if (item.Handler is not null)
            {
                var runner = RunnerFor(item) ?? throw new PermanentDownloadException($"Haul can't download this: it needs {item.Handler}, which isn't set up.");
                await runner.RunAsync(item, options, cts.Token).ConfigureAwait(false);
            }
            else
            {
                await _downloader.RunAsync(item, options, cts.Token).ConfigureAwait(false);
            }

            lock (_gate)
            {
                Hold(item.Id);
            }
            item.Status = DownloadStatus.Completed;
            item.CompletedAt = DateTimeOffset.Now;
            item.MirrorSwitches = 0;
            item.BytesPerSecond = 0;
            if (settings.KeepHistory)
            {
                History.Add(item);
            }
            try
            {
                Completed?.Invoke(this, item);
                AfterDownload(item);
                if (settings.ConvertVideosToMp4 && item.Handler == YtDlp.Handler && Converter.IsVideo(item.FileName))
                {
                    Convert(item, ConvertKind.Mp4, replace: true);
                }
            }
            finally
            {
                lock (_gate)
                {
                    Release(item.Id);
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Paused, held, removed or shutting down: progress stays in the part file.
            if (item.Status != DownloadStatus.Paused && !_shutdown.IsCancellationRequested)
            {
                // Held back by the schedule: it carries on by itself once the hold is lifted.
                bool restarting;
                lock (_gate)
                {
                    restarting = _restarting.Remove(item.Id);
                }
                item.Status = _held || restarting ? DownloadStatus.Queued : DownloadStatus.Paused;
            }
        }
        catch (Exception ex)
        {
            item.Error = Describe(ex);
            item.Status = DownloadStatus.Failed;
            item.BytesPerSecond = 0;

            // A source that keeps failing (or can't serve the file at all) gives way to the next mirror.
            var retry = ex is not PermanentDownloadException && item.Attempts <= settings.AutoRetries;
            if (retry)
            {
                _ = RetryLaterAsync(item, TimeSpan.FromSeconds(5 * item.Attempts));
            }
            else if (!SwitchMirror(item))
            {
                if (item.Mirrors.Count > 0)
                {
                    item.Error += $" (Tried all {item.Mirrors.Count + 1} sources.)";
                }
                Failed?.Invoke(this, item);
            }
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(item.Id);
                _restarting.Remove(item.Id); // finished or failed before the restart took effect
            }
            cts.Dispose();
            MarkChanged();
            Pump();
        }
    }

    private async Task RetryLaterAsync(DownloadItem item, TimeSpan delay)
    {
        lock (_gate)
        {
            _retriesPending++;
        }

        try
        {
            // Wait in steps so a download that was removed or resumed by hand stops counting at once.
            var until = DateTime.UtcNow + delay;
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), _shutdown.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (item.Status != DownloadStatus.Failed || !_items.Contains(item))
                    {
                        return;
                    }
                }
            }

            lock (_gate)
            {
                if (item.Status != DownloadStatus.Failed || !_items.Contains(item))
                {
                    return;
                }
                item.Status = DownloadStatus.Queued;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            lock (_gate)
            {
                _retriesPending--;
            }
            MarkChanged();
        }

        Pump();
    }

    /// <summary>Raised on a worker thread when a finished download doesn't match its checksum.</summary>
    public event EventHandler<DownloadItem>? ChecksumFailed;

    /// <summary>
    /// After a download: a checksum file checks the downloads it lists; any other file is checked against a
    /// checksum file next to it, if there is one, and then extracted.
    /// </summary>
    private void AfterDownload(DownloadItem item)
    {
        var settings = _settings();
        if (settings.VerifyChecksums && ChecksumFile.IsChecksumFile(item.FileName))
        {
            CheckListedIn(item);
        }

        if (settings.VerifyChecksums && item.Verification == VerifyState.None && FindChecksum(item) is { } found)
        {
            _ = VerifyAsync(item, found.Expected, found.Source);
            return; // extracts once the check passes
        }

        if (ShouldExtract(item))
        {
            Extract(item);
        }
    }

    /// <summary>
    /// Whether a download is done with everything: downloaded, checked against its checksum and, if it is to be
    /// extracted, extracted (or failed to). False while any of that is still going on.
    /// </summary>
    public bool IsSettled(DownloadItem item)
    {
        lock (_gate)
        {
            return item.Status == DownloadStatus.Completed && !_settling.ContainsKey(item.Id)
                && item.Verification != VerifyState.Checking && item.Extraction != ExtractState.Extracting
                && item.Conversion != ConvertState.Converting;
        }
    }

    /// <summary>Whether a finished archive is extracted: its own choice, or the setting.</summary>
    private bool ShouldExtract(DownloadItem item) => item.Extract ?? _settings().ExtractArchives;

    /// <summary>Whether two downloads are in the same folder, not counting the folders types are sorted into.</summary>
    private bool SameFolder(DownloadItem a, DownloadItem b)
    {
        var root = _settings().DownloadDirectory;
        return string.Equals(FileKinds.Unsorted(a.Directory, root), FileKinds.Unsorted(b.Directory, root), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The checksum for a finished download from a checksum file in its folder that is in the list.</summary>
    private (string Expected, string Source)? FindChecksum(DownloadItem item)
    {
        List<DownloadItem> files;
        lock (_gate)
        {
            files = [.. _items.Where(i => i.Status == DownloadStatus.Completed && i != item
                && ChecksumFile.IsChecksumFile(i.FileName)
                && SameFolder(i, item))];
        }

        foreach (var file in files)
        {
            foreach (var entry in ReadChecksums(file))
            {
                if (string.Equals(entry.FileName, item.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    return (entry.Expected, file.FileName);
                }
            }
        }
        return null;
    }

    /// <summary>A checksum file finished: check the finished downloads it lists that weren't checked yet.</summary>
    private void CheckListedIn(DownloadItem checksumFile)
    {
        var entries = ReadChecksums(checksumFile);
        if (entries.Count == 0)
        {
            return;
        }

        List<(DownloadItem Item, ChecksumEntry Entry)> toCheck = [];
        lock (_gate)
        {
            foreach (var item in _items)
            {
                if (item == checksumFile || item.Status != DownloadStatus.Completed || item.Verification != VerifyState.None
                    || !SameFolder(item, checksumFile))
                {
                    continue;
                }
                if (entries.FirstOrDefault(e => string.Equals(e.FileName, item.FileName, StringComparison.OrdinalIgnoreCase)) is { } entry
                    && File.Exists(item.FullPath))
                {
                    toCheck.Add((item, entry));
                }
            }
        }

        foreach (var (item, entry) in toCheck)
        {
            _ = VerifyAsync(item, entry.Expected, checksumFile.FileName);
        }
    }

    private static IReadOnlyList<ChecksumEntry> ReadChecksums(DownloadItem file)
    {
        try
        {
            return File.Exists(file.FullPath) ? ChecksumFile.Read(file.FullPath) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Checks a finished download against the site's checksum or a checksum file in the list.
    /// Returns false when no checksum is known for it.
    /// </summary>
    public bool CheckAgain(DownloadItem item)
    {
        if (item.Status != DownloadStatus.Completed || !File.Exists(item.FullPath))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(item.ExpectedHash))
        {
            _ = VerifyAsync(item, item.ExpectedHash, null);
            return true;
        }

        if (FindChecksum(item) is { } found)
        {
            _ = VerifyAsync(item, found.Expected, found.Source);
            return true;
        }
        return false;
    }

    /// <summary>Whether a checksum is known for a finished download.</summary>
    public bool HasChecksum(DownloadItem item) => !string.IsNullOrWhiteSpace(item.ExpectedHash) || FindChecksum(item) is not null;

    private readonly SemaphoreSlim _verifyGate = new(1, 1);

    /// <summary>Hashes the file (one at a time), records the result, and then extracts it if it passed.</summary>
    private async Task VerifyAsync(DownloadItem item, string expected, string? source)
    {
        lock (_gate)
        {
            if (item.Verification == VerifyState.Checking)
            {
                return;
            }
            item.Verification = VerifyState.Checking;
            item.VerifyMessage = null;
            item.VerifyProgress = 0;
            Hold(item.Id);
        }
        MarkChanged();
        try
        {
            await CheckAsync(item, expected, source).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                Release(item.Id);
            }
            MarkChanged();
        }
    }

    private async Task CheckAsync(DownloadItem item, string expected, string? source)
    {
        var (algorithm, hash) = FileHash.Split(expected);
        var name = ChecksumFile.Display(algorithm);
        var against = source is null ? "the site's checksum" : source;
        try
        {
            await _verifyGate.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            try
            {
                var progress = new SyncProgress(p => item.VerifyProgress = p);
                var actual = await Task.Run(() => FileHash.ComputeAsync(item.FullPath, algorithm, progress, _shutdown.Token)).ConfigureAwait(false);
                if (string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase))
                {
                    item.Verification = VerifyState.Passed;
                    item.VerifyMessage = $"{name} matches {against}";
                }
                else
                {
                    item.Verification = VerifyState.Failed;
                    item.VerifyMessage = (source is null
                        ? $"Doesn't match the site's {name} checksum."
                        : $"Doesn't match its {name} checksum in {source}.") + " The file may be damaged.";
                }
            }
            finally
            {
                _verifyGate.Release();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            item.Verification = VerifyState.Checking; // checked again on the next start
            return;
        }
        catch (FileNotFoundException)
        {
            item.Verification = VerifyState.None; // gone (deleted, or extracted and removed)
            item.VerifyMessage = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            item.Verification = VerifyState.None;
            item.VerifyMessage = "Couldn't check the file: " + ex.Message;
        }
        finally
        {
            MarkChanged();
        }

        if (item.Verification == VerifyState.Failed)
        {
            ChecksumFailed?.Invoke(this, item);
            if (IsArchive(item))
            {
                Extract(item); // marks the set as blocked
            }
        }
        else if (item.Verification == VerifyState.Passed && ShouldExtract(item) && IsArchive(item)
            && item.Extraction is ExtractState.None or ExtractState.Waiting)
        {
            Extract(item);
        }
    }

    /// <summary>Deletes the finished (damaged) file and downloads it again from the start.</summary>
    public void DownloadAgain(DownloadItem item)
    {
        lock (_gate)
        {
            if (item.IsActive || item.Status == DownloadStatus.Queued || item.Verification == VerifyState.Checking
                || item.Conversion == ConvertState.Converting || !_items.Contains(item))
            {
                return;
            }

            if (item.Status == DownloadStatus.Completed)
            {
                TryDelete(item.FullPath);
            }
            DeletePartial(item);
            item.ResetProgress();
            item.Status = DownloadStatus.Queued;
            item.Error = null;
            item.Attempts = 0;
            item.CompletedAt = null;
            item.Verification = VerifyState.None;
            item.VerifyMessage = null;
            item.Extraction = ExtractState.None;
            item.ExtractMessage = null;
            item.Conversion = ConvertState.None;
            item.ConvertMessage = null;
        }

        MarkChanged();
        Pump();
    }

    /// <summary>
    /// Sets (or with null, clears) the archive password of downloads. Archives among them that stopped for a
    /// password are extracted again with it.
    /// </summary>
    public void SetPassword(IEnumerable<DownloadItem> items, string? password)
    {
        password = string.IsNullOrEmpty(password) ? null : password;
        var retry = new List<DownloadItem>();
        lock (_gate)
        {
            foreach (var item in items)
            {
                item.Password = password;
                if (password is not null && item.Status == DownloadStatus.Completed && item.Extraction == ExtractState.NeedsPassword)
                {
                    retry.Add(item);
                }
            }
        }

        MarkChanged();
        foreach (var item in retry)
        {
            Extract(item);
        }
    }

    /// <summary>Downloads stopped only to start again at once with new settings.</summary>
    private readonly HashSet<Guid> _restarting = [];

    /// <summary>
    /// Gives downloads settings of their own; null means "as in Settings" (or, for the speed, no limit of its own).
    /// A new speed limit applies at once. Running downloads whose connection count changes restart to use it,
    /// keeping what they have. A finished archive that should now be extracted is extracted.
    /// </summary>
    public void SetDownloadSettings(IEnumerable<DownloadItem> items, int? connections, int? speedLimitKBps, bool? extract)
    {
        connections = connections is { } c ? Math.Clamp(c, 1, 32) : null;
        var restart = new List<CancellationTokenSource>();
        var toExtract = new List<DownloadItem>();
        lock (_gate)
        {
            foreach (var item in items)
            {
                if (item.MaxConnections != connections && _running.TryGetValue(item.Id, out var cts) && item.Status != DownloadStatus.Verifying)
                {
                    _restarting.Add(item.Id);
                    restart.Add(cts);
                }

                item.MaxConnections = connections;
                item.SpeedLimitKBps = speedLimitKBps;
                var wasExtracting = item.Extract ?? _settings().ExtractArchives;
                item.Extract = extract;
                if (!wasExtracting && extract == true && item.Status == DownloadStatus.Completed && IsArchive(item)
                    && item.Extraction == ExtractState.None && item.Verification != VerifyState.Checking && File.Exists(item.FullPath))
                {
                    toExtract.Add(item);
                }
            }
        }

        foreach (var cts in restart)
        {
            cts.Cancel();
        }
        MarkChanged();
        foreach (var item in toExtract)
        {
            Extract(item);
        }
    }

    /// <summary>Whether the item is an archive (or a part of one) that Haul can extract.</summary>
    public static bool IsArchive(DownloadItem item) => ArchiveNames.Parse(item.FileName) is not null;

    /// <summary>
    /// Extracts the archive the item is (a part of), once every part in the list has finished
    /// downloading; until then the finished parts wait. <paramref name="password"/> is tried first.
    /// </summary>
    public void Extract(DownloadItem item, string? password = null)
    {
        if (ArchiveNames.Parse(item.FileName) is not { } name)
        {
            return;
        }

        List<DownloadItem> set;
        string setKey;
        Extraction extraction;
        lock (_gate)
        {
            set = [.. _items
                .Where(i => string.Equals(i.Directory, item.Directory, StringComparison.OrdinalIgnoreCase)
                    && ArchiveNames.Parse(i.FileName)?.Key == name.Key)
                .OrderBy(i => ArchiveNames.Parse(i.FileName)!.Index)];
            if (set.Count == 0 || set.Any(i => i.Extraction == ExtractState.Extracting))
            {
                return;
            }

            if (set.FirstOrDefault(i => i.Verification == VerifyState.Failed) is { } damaged)
            {
                foreach (var part in set.Where(i => i.Status == DownloadStatus.Completed))
                {
                    part.Extraction = ExtractState.Failed;
                    part.ExtractMessage = $"{damaged.FileName} doesn't match its checksum. Download it again first.";
                }
                MarkChanged();
                return;
            }

            // A part still being checked extracts the set when its check passes.
            var pending = set.Count(i => i.Status != DownloadStatus.Completed || i.Verification == VerifyState.Checking);
            if (pending > 0)
            {
                foreach (var part in set.Where(i => i.Status == DownloadStatus.Completed))
                {
                    part.Extraction = ExtractState.Waiting;
                    part.ExtractMessage = $"Waiting for {pending} more part{(pending == 1 ? "" : "s")}";
                }
                MarkChanged();
                return;
            }

            setKey = item.Directory.ToLowerInvariant() + "|" + name.Key;
            extraction = new Extraction(set, new CancellationTokenSource());
            if (!_extracting.TryAdd(setKey, extraction))
            {
                return;
            }

            foreach (var part in set)
            {
                part.Extraction = ExtractState.Extracting;
                part.ExtractMessage = null;
                part.ExtractProgress = 0;
                Hold(part.Id); // until its Extracted / ExtractionFailed event is out
            }
        }

        MarkChanged();
        _ = Task.Run(() => ExtractSetAsync(setKey, extraction, item.Directory, name.Key, password));
    }

    /// <summary>
    /// Stops extracting the archive the item is (a part of), or takes it out of the queue. What was extracted so
    /// far is deleted and the archive stays. It isn't extracted again unless asked to.
    /// </summary>
    public void StopExtracting(DownloadItem item)
    {
        lock (_gate)
        {
            StopExtractingLocked(item);
        }
    }

    private void StopExtractingLocked(DownloadItem item)
    {
        foreach (var extraction in _extracting.Values.Where(e => e.Parts.Contains(item)).ToList())
        {
            extraction.Stop.Cancel();
        }
    }

    private void ResumeWaitingExtractions()
    {
        List<DownloadItem> waiting;
        lock (_gate)
        {
            waiting = [.. _items.Where(i => i.Extraction == ExtractState.Waiting && i.Status == DownloadStatus.Completed)];
        }

        foreach (var item in waiting)
        {
            Extract(item);
        }
    }

    private async Task ExtractSetAsync(string setKey, Extraction extraction, string directory, string key, string? password)
    {
        var (set, stop) = extraction;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, stop.Token);
        var lead = set[0];
        void Finish(ExtractState state, string? message, string? output = null)
        {
            foreach (var part in set)
            {
                part.Extraction = state;
                part.ExtractMessage = message;
                part.ExtractedTo = output ?? part.ExtractedTo;
            }
        }

        try
        {
            await _extractGate.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                var volumes = Directory.Exists(directory) ? ArchiveNames.VolumesIn(directory, key) : [];
                if (volumes.Count == 0)
                {
                    throw new ArchiveDamagedException("The archive is no longer in the download folder.");
                }

                // The one just typed in, then the ones given with the links, then the saved ones.
                IEnumerable<string> passwords = set.Select(i => i.Password).OfType<string>().Distinct().Concat(Passwords.Passwords);
                if (!string.IsNullOrEmpty(password))
                {
                    passwords = passwords.Prepend(password);
                }
                passwords = passwords.Distinct();

                var progress = new SyncProgress(p =>
                {
                    foreach (var part in set)
                    {
                        part.ExtractProgress = p;
                    }
                });

                var result = await ArchiveExtractor.ExtractAsync(volumes, passwords, progress, cts.Token).ConfigureAwait(false);
                if (result.Password is not null)
                {
                    Passwords.Add(result.Password);
                }

                Finish(ExtractState.Extracted, null, result.OutputPath);
                if (_settings().DeleteArchiveAfterExtract)
                {
                    foreach (var volume in volumes)
                    {
                        TryDelete(volume);
                    }
                }
            }
            finally
            {
                _extractGate.Release();
            }

            Extracted?.Invoke(this, lead);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            foreach (var part in set)
            {
                part.Extract = false; // nor after a later checksum check
            }
            Finish(ExtractState.None, null);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            Finish(ExtractState.Waiting, null); // picked up again on the next start
        }
        catch (ArchivePasswordException ex)
        {
            Finish(ExtractState.NeedsPassword, ex.Message);
            ExtractionFailed?.Invoke(this, lead);
        }
        catch (Exception ex)
        {
            Finish(ExtractState.Failed, ex is ArchiveDamagedException ? ex.Message : "Extraction failed: " + Describe(ex));
            ExtractionFailed?.Invoke(this, lead);
        }
        finally
        {
            lock (_gate)
            {
                _extracting.Remove(setKey);
                foreach (var part in set)
                {
                    Release(part.Id);
                }
            }
            stop.Dispose();
            MarkChanged();
        }
    }

    /// <summary>Whether a finished download can be converted now (it's a video or song, and FFmpeg is there).</summary>
    public bool CanConvert(DownloadItem item) =>
        Converter is { IsAvailable: true } && item.Status == DownloadStatus.Completed && Converter.IsMedia(item.FileName)
        && item.Conversion != ConvertState.Converting && item.Verification != VerifyState.Checking && File.Exists(item.FullPath);

    /// <summary>Where a conversion writes until it's done (hidden, beside the file).</summary>
    private static string ConvertTemporary(DownloadItem item) => Path.Combine(item.Directory, "." + item.Id.ToString("N") + ".haulconvert");

    /// <summary>
    /// Converts a finished video or song with FFmpeg, one at a time. The converted copy goes beside it; with
    /// <paramref name="replace"/>, it takes the original's place and the item follows it.
    /// </summary>
    public void Convert(DownloadItem item, ConvertKind kind, bool replace = false)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (Converter is null || item.Status != DownloadStatus.Completed || item.Conversion == ConvertState.Converting
                || _converting.ContainsKey(item.Id) || !_items.Contains(item))
            {
                return;
            }
            cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            _converting[item.Id] = cts;
            item.Conversion = ConvertState.Converting;
            item.ConvertMessage = _convertGate.CurrentCount == 0 ? "Waiting to convert" : null;
            item.ConvertProgress = 0;
            Hold(item.Id); // until its Converted / ConversionFailed event is out
        }

        MarkChanged();
        _ = Task.Run(() => ConvertItemAsync(item, kind, replace, cts));
    }

    /// <summary>Stops converting a file; the original stays as it was.</summary>
    public void StopConverting(DownloadItem item)
    {
        lock (_gate)
        {
            if (_converting.TryGetValue(item.Id, out var cts))
            {
                cts.Cancel();
            }
        }
    }

    private async Task ConvertItemAsync(DownloadItem item, ConvertKind kind, bool replace, CancellationTokenSource cts)
    {
        var converter = Converter!;
        var temporary = ConvertTemporary(item);
        var raise = false;
        try
        {
            await _convertGate.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                var input = item.FullPath;
                if (!File.Exists(input))
                {
                    throw new ConvertException("The file is no longer in the download folder.");
                }
                item.ConvertMessage = null;
                MarkChanged();

                var progress = new SyncProgress(p => item.ConvertProgress = p);
                if (!await converter.ConvertAsync(input, kind, temporary, progress, cts.Token).ConfigureAwait(false))
                {
                    item.Conversion = replace ? ConvertState.None : ConvertState.Converted;
                    item.ConvertMessage = replace ? null : "Already " + (kind is ConvertKind.Mp4 ? "an MP4 that plays everywhere" : "in that format") + "; nothing to convert.";
                    item.ConvertedTo = replace ? item.ConvertedTo : input;
                }
                else
                {
                    var name = Converter.OutputName(item.FileName, kind);
                    if (replace && Path.GetExtension(name).Equals(Path.GetExtension(input), StringComparison.OrdinalIgnoreCase))
                    {
                        File.Move(temporary, input, overwrite: true);
                    }
                    else
                    {
                        string target;
                        lock (_gate)
                        {
                            target = Path.Combine(item.Directory, FileNames.MakeUnique(item.Directory, name, IsPathTaken));
                        }
                        File.Move(temporary, target);
                        if (replace)
                        {
                            TryDelete(input);
                            item.FileName = Path.GetFileName(target);
                        }
                        else
                        {
                            item.ConvertedTo = target;
                        }
                    }
                    if (replace)
                    {
                        item.TotalBytes = new FileInfo(item.FullPath).Length;
                    }
                    item.Conversion = ConvertState.Converted;
                    item.ConvertMessage = replace ? "Converted to " + Converter.Describe(kind) : null;
                    raise = true;
                }
            }
            finally
            {
                _convertGate.Release();
            }

            if (raise)
            {
                Converted?.Invoke(this, item);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Stopped, removed or shutting down: the original is as it was.
            item.Conversion = ConvertState.None;
            item.ConvertMessage = null;
            TryDelete(temporary);
        }
        catch (Exception ex)
        {
            TryDelete(temporary);
            item.Conversion = ConvertState.Failed;
            item.ConvertMessage = ex is ConvertException ? ex.Message : "Converting failed: " + Describe(ex);
            ConversionFailed?.Invoke(this, item);
        }
        finally
        {
            lock (_gate)
            {
                _converting.Remove(item.Id);
                Release(item.Id);
            }
            cts.Dispose();
            MarkChanged();
        }
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    internal static string Describe(Exception ex) => ex switch
    {
        PermanentDownloadException p => p.Message,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } or HttpRequestException { Message: "The server is busy or limiting connections." }
            => "The server is busy or limiting connections. It will be tried again; fewer connections per download (Settings) can help.",
        HttpRequestException { StatusCode: HttpStatusCode code } => $"The server answered {(int)code} ({code}).",
        HttpRequestException h when h.InnerException is System.Net.Sockets.SocketException => "Could not reach the server. Check your connection.",
        HttpRequestException h => h.Message,
        TimeoutException => "The server stopped responding.",
        UnauthorizedAccessException => "Haul is not allowed to write to the download folder.",
        IOException io when (io.HResult & 0xFFFF) == 112 => "The disk is full.",
        _ => ex.Message,
    };

    private void MarkChanged()
    {
        _dirty = true;
        ListChanged?.Invoke(this, EventArgs.Empty);

        var busy = IsBusy;
        if (Interlocked.Exchange(ref _wasBusy, busy ? 1 : 0) != (busy ? 1 : 0))
        {
            BusyChanged?.Invoke(this, busy);
        }
    }

    private int _wasBusy;
    private int _retriesPending;

    /// <summary>
    /// Whether anything is still going on: downloads running or waiting their turn, a failed download
    /// about to be retried, or an archive being extracted.
    /// </summary>
    public bool IsBusy
    {
        get
        {
            lock (_gate)
            {
                return _retriesPending > 0 || _extracting.Count > 0 || _converting.Count > 0
                    || _items.Any(i => i.Status == DownloadStatus.Queued || i.IsActive || i.Verification == VerifyState.Checking);
            }
        }
    }

    /// <summary>Raised on a worker thread when <see cref="IsBusy"/> changes; the argument is the new value.</summary>
    public event EventHandler<bool>? BusyChanged;

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var ticks = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                double total = 0;
                foreach (var item in Items)
                {
                    var received = item.ReceivedBytes;
                    lock (_gate)
                    {
                        _lastReceived.TryGetValue(item.Id, out var last);
                        _lastReceived[item.Id] = received;
                        if (item.Status == DownloadStatus.Downloading)
                        {
                            var delta = Math.Max(0, received - last);
                            // Smooth the figure so it does not jump around.
                            item.BytesPerSecond = item.BytesPerSecond <= 0 ? delta : (item.BytesPerSecond * 0.6) + (delta * 0.4);
                            total += item.BytesPerSecond;
                            _dirty = true;
                        }
                        else
                        {
                            item.BytesPerSecond = 0;
                        }
                    }
                }

                TotalBytesPerSecond = total;

                if (++ticks % 5 == 0 && _dirty)
                {
                    _dirty = false;
                    try
                    {
                        Save();
                    }
                    catch (IOException)
                    {
                        _dirty = true;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);

        // Wait briefly for transfers to stop so their progress is saved accurately.
        for (var i = 0; i < 20; i++)
        {
            lock (_gate)
            {
                if (_running.Count == 0)
                {
                    break;
                }
            }
            await Task.Delay(50).ConfigureAwait(false);
        }

        try
        {
            await _ticker.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        Save();
        _shutdown.Dispose();
    }
}

public static class HaulHttp
{
    public static HttpClient Create(Accounts.AccountStore? accounts = null)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 20,
            MaxConnectionsPerServer = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            EnableMultipleHttp2Connections = true,
            ConnectCallback = FastConnect.ConnectAsync,
        };

        HttpMessageHandler pipeline = accounts is null ? handler : new Accounts.AccountHandler(accounts) { InnerHandler = handler };
        var http = new HttpClient(pipeline)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Haul/1.0");
        return http;
    }
}
