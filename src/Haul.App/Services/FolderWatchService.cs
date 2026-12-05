using Haul.Core.Links;
using Haul.Core.Util;

namespace Haul.Services;

/// <summary>
/// Watches the folder set in Settings for link lists (.txt, .crawljob, .url, .html, .meta4). Each file that appears is
/// read, moved into the folder's "Added" subfolder so it's never added twice, and its links go to the link grabber.
/// </summary>
public static class FolderWatchService
{
    public const string AddedFolder = "Added";

    private static readonly Lock Gate = new();
    private static FileSystemWatcher? _watcher;
    private static Timer? _timer;
    private static string _folder = "";
    private static int _scanning;
    private static int _scanQueued;

    /// <summary>Raised on a worker thread for each file taken in: its name and the jobs read from it (none if unreadable).</summary>
    public static event Action<string, IReadOnlyList<LinkJob>, string?>? FileFound;

    public static void Initialize()
    {
        Apply();
        AppServices.Settings.Changed += (_, _) => Apply();

        // The watcher can miss files (network folders, many at once): look every few seconds as well.
        _timer = new Timer(_ => Scan(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public static void Shutdown()
    {
        _timer?.Dispose();
        lock (Gate)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    private static void Apply()
    {
        var folder = AppServices.Settings.Current.WatchFolder?.Trim() ?? "";
        lock (Gate)
        {
            if (string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _watcher?.Dispose();
            _watcher = null;
            _folder = folder;
            if (folder.Length == 0 || !Directory.Exists(folder))
            {
                return;
            }

            try
            {
                _watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = false };
                _watcher.Created += (_, _) => ScanSoon();
                _watcher.Renamed += (_, _) => ScanSoon();
                _watcher.Changed += (_, _) => ScanSoon();
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                _watcher = null; // the timer still looks
            }
        }

        Scan();
    }

    /// <summary>Waits a moment, since a file is often still being written when it shows up.</summary>
    private static void ScanSoon()
    {
        if (Interlocked.Exchange(ref _scanQueued, 1) == 0)
        {
            _ = Task.Delay(700).ContinueWith(_ =>
            {
                Interlocked.Exchange(ref _scanQueued, 0);
                Scan();
            }, TaskScheduler.Default);
        }
    }

    private static void Scan()
    {
        var folder = _folder;
        if (folder.Length == 0 || Interlocked.Exchange(ref _scanning, 1) == 1)
        {
            return;
        }

        try
        {
            if (!Directory.Exists(folder))
            {
                return;
            }

            foreach (var path in Directory.EnumerateFiles(folder).Where(LinkFiles.IsLinkFile).ToList())
            {
                Take(folder, path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder went away or can't be read right now: try again next time.
        }
        finally
        {
            Interlocked.Exchange(ref _scanning, 0);
        }
    }

    private static void Take(string folder, string path)
    {
        var name = Path.GetFileName(path);
        IReadOnlyList<LinkJob> jobs = [];
        string? error = null;
        try
        {
            // Still being written (or open elsewhere): leave it for the next look.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
            }

            jobs = LinkFiles.Read(path);
        }
        catch (IOException) when (File.Exists(path) && IsLocked(path))
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }

        // Moved out of the way first, so it can never be added twice.
        try
        {
            var added = Directory.CreateDirectory(Path.Combine(folder, AddedFolder)).FullName;
            File.Move(path, Path.Combine(added, FileNames.MakeUnique(added, name)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // try again next time
        }

        FileFound?.Invoke(name, jobs, error);
    }

    private static bool IsLocked(string path)
    {
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
            }
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
