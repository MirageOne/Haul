using Haul.Core.Accounts;
using Haul.Core.Archives;
using Haul.Core.Downloads;
using Haul.Core.Plugins;
using Haul.Core.Scripts;
using Haul.Core.Settings;
using Haul.Core.Video;

namespace Haul.Services;

/// <summary>App-wide singletons.</summary>
public static class AppServices
{
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Haul's folder; the first use moves what an older Haul kept elsewhere into it.</summary>
    public static string DataDirectory { get; } = DataFolder.Prepare(LocalAppData);

    /// <summary>Where a browser extension called <paramref name="name"/> is unpacked.</summary>
    public static string ExtensionDirectory(string name) => DataFolder.ExtensionPath(LocalAppData, DataDirectory, name);

    public static SettingsStore Settings { get; private set; } = null!;

    public static HttpClient Http { get; private set; } = null!;

    public static DownloadManager Downloads { get; private set; } = null!;

    public static AccountStore Accounts { get; private set; } = null!;

    public static PluginHost Plugins { get; private set; } = null!;

    public static PasswordStore Passwords { get; private set; } = null!;

    public static HistoryStore History { get; private set; } = null!;

    public static ScriptRunner Scripts { get; private set; } = null!;

    /// <summary>yt-dlp and FFmpeg, for video sites.</summary>
    public static VideoTools Videos { get; private set; } = null!;

    private static readonly CancellationTokenSource Stopping = new();

    public static string ScriptLogPath => Path.Combine(DataDirectory, "scripts.log");

    public static void Initialize()
    {
        Directory.CreateDirectory(DataDirectory);
        Settings = new SettingsStore(Path.Combine(DataDirectory, "settings.json"));
        Accounts = new AccountStore(Path.Combine(DataDirectory, "accounts.json"));
        Http = HaulHttp.Create(Accounts);
        Videos = new VideoTools(Http, Path.Combine(DataDirectory, "tools"));
        Plugins = new PluginHost(Http, id => !Settings.Current.DisabledPlugins.Contains(id))
        {
            LinkPlugins = [.. BuiltInPlugins.Link(), new VideoPlugin(Videos, () => Settings.Current.VideoQuality)],
        };
        Passwords = new PasswordStore(Path.Combine(DataDirectory, "passwords.dat"));
        History = new HistoryStore(Path.Combine(DataDirectory, "history.json"));
        Downloads = new DownloadManager(Http, new DownloadStore(Path.Combine(DataDirectory, "downloads.json")), () => Settings.Current,
            Passwords, History)
        {
            Runners = [new YtDlpRunner(Videos, () => Settings.Current, Path.Combine(DataDirectory, "video-parts"))],
            Converter = new Converter(Videos),
        };
        // The sites keep changing, so Haul's own yt-dlp is kept current (checked once a day).
        _ = Task.Run(() => Videos.UpdateIfDueAsync(Stopping.Token));
        Settings.Changed += (_, _) => Downloads.ApplySettings();
        Downloads.ApplySettings();
        SchedulerService.Initialize();
        Downloads.Load();
        if (History.IsNew)
        {
            // The first time: start the history with what the list already finished.
            History.Add(Downloads.Items.Where(i => i.Status == DownloadStatus.Completed).Select(HistoryEntry.From));
        }
        Scripts = new ScriptRunner(Downloads, () => Settings.Current, ScriptLogPath);
        NotificationService.Initialize();
        FinishActions.Initialize();
    }

    public static void Shutdown()
    {
        Stopping.Cancel();
        NotificationService.Shutdown();
        FinishActions.Shutdown();
        SchedulerService.Shutdown();
        FolderWatchService.Shutdown();
        RemoteService.Shutdown();
        BrowserService.Shutdown();
        UpdateService.Shutdown();
        Scripts.Dispose();
        // Stop transfers and save resume points; bounded so closing never hangs.
        Task.Run(async () => await Downloads.DisposeAsync()).Wait(TimeSpan.FromSeconds(4));
    }
}
