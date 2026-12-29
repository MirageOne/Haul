using System.Text.Json;
using System.Text.Json.Serialization;

namespace Haul.Core.Settings;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>The quality video downloads (through yt-dlp) aim for: the best up to this height, or just the sound.</summary>
public enum VideoQuality
{
    Best,
    P2160,
    P1440,
    P1080,
    P720,
    P480,
    AudioOnly,
}

public sealed class HaulSettings
{
    public string DownloadDirectory { get; set; } = DefaultDownloadDirectory();

    /// <summary>Put each package in its own subfolder of the download folder.</summary>
    public bool SubfolderPerPackage { get; set; }

    /// <summary>Sort downloads into Videos, Music, Documents… folders by their type (outside the package's folder).</summary>
    public bool SubfolderPerType { get; set; }

    public int MaxConcurrentDownloads { get; set; } = 3;

    public int ConnectionsPerDownload { get; set; } = 8;

    /// <summary>Whole-app limit in KB/s; 0 means unlimited.</summary>
    public int SpeedLimitKBps { get; set; }

    /// <summary>Times a failed download is tried again on its own before it stays failed.</summary>
    public int AutoRetries { get; set; } = 3;

    public bool MonitorClipboard { get; set; } = true;

    /// <summary>A folder to watch for link lists (.txt, .crawljob, .url, .html); empty means off.</summary>
    public string WatchFolder { get; set; } = "";

    /// <summary>Links from the watched folder start once checked instead of waiting in the link grabber.</summary>
    public bool WatchFolderAutoStart { get; set; }

    public bool ResumeOnStartup { get; set; } = true;

    /// <summary>Look for a new Haul on GitHub shortly after starting, and daily.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>The release tag the user chose to skip; it isn't offered again.</summary>
    public string? SkippedUpdate { get; set; }

    /// <summary>Take links from the Haul browser extension (through native messaging).</summary>
    public bool BrowserIntegration { get; set; } = true;

    /// <summary>Take links from Click'n'Load buttons on download sites (on 127.0.0.1:9666).</summary>
    public bool ClickNLoad { get; set; }

    /// <summary>Serve the remote-control page and API.</summary>
    public bool RemoteEnabled { get; set; }

    public int RemotePort { get; set; } = Remote.RemoteControl.DefaultPort;

    /// <summary>Let devices on the home network in, not just this PC.</summary>
    public bool RemoteAllowNetwork { get; set; } = true;

    /// <summary>The remote-control access key, encrypted for the Windows account (DPAPI).</summary>
    public string? RemoteKeyProtected { get; set; }

    /// <summary>Closing the window keeps Haul running in the notification area.</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>The one-time "still running in the notification area" hint was shown.</summary>
    public bool TrayHintShown { get; set; }

    public bool NotifyOnComplete { get; set; } = true;

    /// <summary>Remember finished downloads after they leave the list (and count them as duplicates).</summary>
    public bool KeepHistory { get; set; } = true;

    /// <summary>Stop Windows from going to sleep on its own while downloads run.</summary>
    public bool KeepAwake { get; set; } = true;

    /// <summary>Check downloads against checksum files (.sfv, .md5, .sha256, SHA256SUMS…) downloaded with them.</summary>
    public bool VerifyChecksums { get; set; } = true;

    public bool ExtractArchives { get; set; }

    public bool DeleteArchiveAfterExtract { get; set; }

    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Ids of plugins the user turned off.</summary>
    public List<string> DisabledPlugins { get; set; } = [];

    /// <summary>The quality video downloads aim for.</summary>
    public VideoQuality VideoQuality { get; set; } = VideoQuality.P1080;

    /// <summary>Whether video-site downloads that aren't H.264/AAC MP4 are converted to it (with FFmpeg) when they finish.</summary>
    public bool ConvertVideosToMp4 { get; set; }

    /// <summary>Times to start or pause downloads, or change the speed limit.</summary>
    public List<ScheduleRule> Schedule { get; set; } = [];

    /// <summary>Programs or scripts to run when downloads finish, fail or are extracted.</summary>
    public List<EventScript> Scripts { get; set; } = [];

    public HaulSettings Clone()
    {
        var copy = (HaulSettings)MemberwiseClone();
        copy.DisabledPlugins = [.. DisabledPlugins];
        copy.Schedule = [.. Schedule.Select(r => r.Clone())];
        copy.Scripts = [.. Scripts.Select(r => r.Clone())];
        return copy;
    }

    public static string DefaultDownloadDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;

    public SettingsStore(string path)
    {
        _path = path;
        Current = Load();
    }

    public HaulSettings Current { get; private set; }

    public event EventHandler? Changed;

    public void Update(Action<HaulSettings> change)
    {
        var next = Current.Clone();
        change(next);
        next.MaxConcurrentDownloads = Math.Clamp(next.MaxConcurrentDownloads, 1, 20);
        next.ConnectionsPerDownload = Math.Clamp(next.ConnectionsPerDownload, 1, 32);
        next.SpeedLimitKBps = Math.Max(0, next.SpeedLimitKBps);
        next.AutoRetries = Math.Clamp(next.AutoRetries, 0, 20);
        next.RemotePort = Math.Clamp(next.RemotePort, 1024, 65535);
        Current = next;
        AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(next, Json));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private HaulSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                return JsonSerializer.Deserialize<HaulSettings>(File.ReadAllText(_path), Json) ?? new HaulSettings();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // A damaged settings file should not stop the app from starting.
        }

        return new HaulSettings();
    }
}

internal static class AtomicFile
{
    /// <summary>Writes through a temp file so a crash never leaves a half-written file behind.</summary>
    public static void WriteAllText(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, contents);
        File.Move(temp, path, overwrite: true);
    }
}
