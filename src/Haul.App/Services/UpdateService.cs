using System.Diagnostics;
using System.Reflection;
using Haul.Core.Updates;

namespace Haul.Services;

/// <summary>Looks for a new Haul (shortly after starting, then daily) and installs it when asked.</summary>
public static class UpdateService
{
    public const string AfterUpdateArgument = "--after-update";

    private static Updater? _updater;
    private static Timer? _timer;
    private static int _checking;

    public static Version CurrentVersion { get; } = Assembly.GetExecutingAssembly().GetName().Version is { } v
        ? new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build))
        : new Version(0, 0, 0);

    /// <summary>The last check's outcome; null before the first.</summary>
    public static UpdateCheckResult? Result { get; private set; }

    public static DateTime? CheckedAt { get; private set; }

    public static bool IsChecking => _checking == 1;

    /// <summary>Set while an update downloads: 0 to 1.</summary>
    public static double? Progress { get; private set; }

    public static string? InstallError { get; private set; }

    /// <summary>Haul was started by an update.</summary>
    public static bool JustUpdated { get; private set; }

    /// <summary>
    /// Only the published single-file Haul.exe can replace itself; a development build (Haul.exe next to its DLLs)
    /// can check, but not install.
    /// </summary>
    public static bool CanInstall { get; } = Updater.IsSingleFile(Environment.ProcessPath, typeof(UpdateService).Assembly.Location);

    public static string ReleasesPage => _updater?.ReleasesPage ?? $"https://github.com/{Updater.Repository}/releases";

    /// <summary>An update the user hasn't skipped, if there is one.</summary>
    public static UpdateInfo? Available => Result is { Status: UpdateCheckStatus.Available, Update: { } update }
        && update.Tag != AppServices.Settings.Current.SkippedUpdate ? update : null;

    /// <summary>Raised (on any thread) when anything above changes.</summary>
    public static event EventHandler? Changed;

    public static void Initialize(IReadOnlyList<string> args)
    {
        JustUpdated = args.Contains(AfterUpdateArgument);
        if (Environment.ProcessPath is { } exe)
        {
            Updater.CleanUp(exe);
            KeepInstalledEntryCurrent(exe);
        }
        TryDeleteDirectory(UpdatesDirectory);

        _updater = new Updater(AppServices.Http);
        _timer = new Timer(_ =>
        {
            if (AppServices.Settings.Current.CheckForUpdates)
            {
                _ = CheckAsync();
            }
        }, null, TimeSpan.FromSeconds(20), TimeSpan.FromHours(24));
    }

    public static void Shutdown() => _timer?.Dispose();

    /// <summary>The uninstall entry Haul's setup makes (its AppId in installer\Haul.iss, plus Inno Setup's "_is1").</summary>
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{D1E18D92-D0C2-4052-9500-F8AEEED8C85E}_is1";

    /// <summary>The publisher in that entry; the same as AppPublisher in installer\Haul.iss.</summary>
    private const string Publisher = "MirageOne";

    /// <summary>
    /// When this is the copy the setup installed, keeps what Settings > Apps shows in step after Haul has updated
    /// itself (the setup only wrote it once): the version, and the publisher, which was "Haul" up to 1.0.9 and made
    /// winget take this for another company's Haul.
    /// </summary>
    private static void KeepInstalledEntryCurrent(string exe)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(UninstallKey, writable: true);
            if (key?.GetValue("InstallLocation") is not string location
                || !string.Equals(Path.GetFullPath(location).TrimEnd('\\'), Path.GetDirectoryName(exe), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            var version = CurrentVersion.ToString(3);
            if (key.GetValue("DisplayVersion") as string != version)
            {
                key.SetValue("DisplayVersion", version);
            }
            if (key.GetValue("Publisher") as string != Publisher)
            {
                key.SetValue("Publisher", Publisher);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
        }
    }

    private static string UpdatesDirectory => Path.Combine(AppServices.DataDirectory, "Updates");

    public static async Task CheckAsync()
    {
        if (_updater is null || Interlocked.Exchange(ref _checking, 1) == 1)
        {
            return;
        }

        Changed?.Invoke(null, EventArgs.Empty);
        try
        {
            Result = await _updater.CheckAsync(CurrentVersion);
            CheckedAt = DateTime.Now;
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    public static void Skip(UpdateInfo update)
    {
        AppServices.Settings.Update(s => s.SkippedUpdate = update.Tag);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// Downloads and checks the update, puts it in place of Haul.exe and restarts into it. Returns false (with
    /// <see cref="InstallError"/> set) if it couldn't; Haul keeps running as it was.
    /// </summary>
    public static async Task<bool> InstallAsync(UpdateInfo update)
    {
        if (_updater is null || Progress is not null || !CanInstall)
        {
            return false;
        }

        InstallError = null;
        Progress = 0;
        Changed?.Invoke(null, EventArgs.Empty);
        try
        {
            var progress = new Progress<double>(p =>
            {
                Progress = p;
                Changed?.Invoke(null, EventArgs.Empty);
            });
            var file = await _updater.DownloadAsync(update, UpdatesDirectory, progress);
            var exe = Environment.ProcessPath!;
            try
            {
                Updater.Install(exe, file);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                throw new IOException($"Haul can't replace itself in {Path.GetDirectoryName(exe)}. Download the new version from the release page instead.", ex);
            }

            // The new Haul waits for this one to close before it takes over.
            AppServices.Downloads.Save();
            Process.Start(new ProcessStartInfo(exe)
            {
                ArgumentList = { AfterUpdateArgument, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            });
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or TaskCanceledException)
        {
            InstallError = ex.Message;
            Progress = null;
            Changed?.Invoke(null, EventArgs.Empty);
            return false;
        }
    }

    /// <summary>
    /// Started by an update: waits (up to half a minute) for the Haul that started it to close, so this one doesn't
    /// just hand over to it as a second copy. Returns the arguments without the update marker.
    /// </summary>
    public static string[] WaitForPreviousAfterUpdate(string[] args)
    {
        var at = Array.IndexOf(args, AfterUpdateArgument);
        if (at < 0)
        {
            return args;
        }

        if (at + 1 < args.Length && int.TryParse(args[at + 1], out var pid))
        {
            try
            {
                using var previous = Process.GetProcessById(pid);
                previous.WaitForExit(TimeSpan.FromSeconds(30));
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }
        return WithoutMarker(args);
    }

    /// <summary>The arguments without <c>--after-update &lt;pid&gt;</c>.</summary>
    public static string[] WithoutMarker(IReadOnlyList<string> args)
    {
        var at = args.ToList().IndexOf(AfterUpdateArgument);
        return at < 0 ? [.. args] : [.. args.Where((_, i) => i != at && i != at + 1)];
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
