using System.Text.Json;
using System.Text.Json.Serialization;
using Haul.Core.Settings;

namespace Haul.Core.Downloads;

/// <summary>A finished download, as remembered after it leaves the downloads list.</summary>
public sealed record HistoryEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required string FileName { get; init; }

    public required string Url { get; init; }

    public required string Directory { get; init; }

    public string Package { get; init; } = "";

    public long Size { get; init; } = -1;

    public DateTimeOffset CompletedAt { get; init; }

    [JsonIgnore]
    public string FullPath => Path.Combine(Directory, FileName);

    [JsonIgnore]
    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var uri) ? uri.Host : "";

    public static HistoryEntry From(DownloadItem item) => new()
    {
        FileName = item.FileName,
        Url = item.Url,
        Directory = item.Directory,
        Package = item.Package,
        Size = Math.Max(item.TotalBytes, item.ReceivedBytes),
        CompletedAt = item.CompletedAt ?? DateTimeOffset.Now,
    };
}

/// <summary>
/// Every finished download, newest first, kept in history.json after the download leaves the list. Holds at
/// most <see cref="MaxEntries"/>; the oldest go first.
/// </summary>
public sealed class HistoryStore
{
    public const int MaxEntries = 20_000;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly string? _path;
    private readonly Lock _gate = new();
    private readonly List<HistoryEntry> _entries;
    private readonly HashSet<string> _urlKeys = [];
    private readonly HashSet<string> _fileKeys = [];

    /// <param name="path">Where to keep it; null keeps it in memory only.</param>
    public HistoryStore(string? path)
    {
        _path = path;
        _entries = Load();
        Reindex();
        IsNew = path is null || !File.Exists(path);
    }

    /// <summary>There was no history file yet when this was opened.</summary>
    public bool IsNew { get; }

    /// <summary>Raised (on any thread) when entries are added or removed.</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<HistoryEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public void Add(DownloadItem item) => Add([HistoryEntry.From(item)]);

    public void Add(IEnumerable<HistoryEntry> entries)
    {
        lock (_gate)
        {
            var before = _entries.Count;
            _entries.AddRange(entries);
            if (_entries.Count == before)
            {
                return;
            }

            // Newest first; the oldest go once there are too many.
            _entries.Sort((a, b) => b.CompletedAt.CompareTo(a.CompletedAt));
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
            }
            Reindex();
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(IEnumerable<Guid> ids)
    {
        var set = ids.ToHashSet();
        lock (_gate)
        {
            if (_entries.RemoveAll(e => set.Contains(e.Id)) == 0)
            {
                return;
            }
            Reindex();
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return;
            }
            _entries.Clear();
            Reindex();
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The newest entry for the same link, or (when the size is known) for a file of the same name and size.
    /// </summary>
    public HistoryEntry? Find(string url, string? resolvedUrl, string fileName, long size)
    {
        var key = Duplicates.UrlKey(url);
        var resolvedKey = Duplicates.UrlKey(resolvedUrl);
        var fileKey = size > 0 ? FileKey(fileName, size) : null;
        lock (_gate)
        {
            if (!(key is not null && _urlKeys.Contains(key)) && !(resolvedKey is not null && _urlKeys.Contains(resolvedKey))
                && !(fileKey is not null && _fileKeys.Contains(fileKey)))
            {
                return null; // the common case, answered without a scan
            }

            return _entries.FirstOrDefault(e =>
                Duplicates.UrlKey(e.Url) is { } k && (k == key || k == resolvedKey)
                || (fileKey is not null && FileKey(e.FileName, e.Size) == fileKey));
        }
    }

    private static string FileKey(string fileName, long size) => fileName.ToLowerInvariant() + "|" + size;

    private void Reindex()
    {
        _urlKeys.Clear();
        _fileKeys.Clear();
        foreach (var entry in _entries)
        {
            if (Duplicates.UrlKey(entry.Url) is { } key)
            {
                _urlKeys.Add(key);
            }
            if (entry.Size > 0)
            {
                _fileKeys.Add(FileKey(entry.FileName, entry.Size));
            }
        }
    }

    private List<HistoryEntry> Load()
    {
        try
        {
            if (_path is not null && File.Exists(_path))
            {
                var list = JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(_path), Json) ?? [];
                list.Sort((a, b) => b.CompletedAt.CompareTo(a.CompletedAt));
                return list;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Damaged: keep a copy and start over rather than fail to start.
            try
            {
                File.Copy(_path!, _path + ".broken", overwrite: true);
            }
            catch (IOException)
            {
            }
        }

        return [];
    }

    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_entries, Json));
        }
        catch (IOException)
        {
            // Saved again with the next change.
        }
    }
}
