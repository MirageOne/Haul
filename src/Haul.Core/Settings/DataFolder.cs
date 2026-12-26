namespace Haul.Core.Settings;

/// <summary>
/// Where Haul keeps its settings, lists and tools: <c>%LOCALAPPDATA%\MirageOne\Haul</c>. Up to 1.0.9 it was
/// <c>%LOCALAPPDATA%\Haul</c>, which another company's app called Haul installs itself into, so Haul moves its own
/// files out of there, by name, and touches nothing else in it.
/// </summary>
public static class DataFolder
{
    /// <summary>What can't be made again. All of it moves, or none of it does.</summary>
    private static readonly string[] Files =
    [
        "settings.json", "accounts.json", "passwords.dat", "downloads.json", "downloads.json.broken",
        "history.json", "history.json.broken", "scripts.log", "crash.log",
    ];

    /// <summary>Large, or only a convenience. One that's in use stays behind and is tried again on the next start.</summary>
    private static readonly string[] Directories = ["tools", "video-parts", "Browser"];

    public static string OldPath(string localAppData) => Path.Combine(localAppData, "Haul");

    public static string NewPath(string localAppData) => Path.Combine(localAppData, "MirageOne", "Haul");

    /// <summary>
    /// The folder to use, after moving what an older Haul left in the old one. That's the old folder when its files
    /// can't be read right now: better there than starting with empty settings. The next start tries again.
    /// </summary>
    public static string Prepare(string localAppData)
    {
        var old = OldPath(localAppData);
        var current = NewPath(localAppData);
        if (!Directory.Exists(current) && !MoveFiles(old, current))
        {
            return old;
        }

        foreach (var name in Directories)
        {
            var from = Path.Combine(old, name);
            var to = Path.Combine(current, name);
            if (Directory.Exists(from) && !Path.Exists(to))
            {
                Try(() => Directory.Move(from, to));
            }
        }
        return current;
    }

    /// <summary>
    /// Where to unpack a browser extension. A browser keeps loading it from the folder the user picked, so one an
    /// older Haul unpacked stays where it is.
    /// </summary>
    public static string ExtensionPath(string localAppData, string dataDirectory, string name)
    {
        var old = Path.Combine(OldPath(localAppData), name);
        return File.Exists(Path.Combine(old, "manifest.json")) ? old : Path.Combine(dataDirectory, name);
    }

    private static bool MoveFiles(string old, string current)
    {
        // Copied to the side first and put in place in one step, so being cut off halfway loses nothing.
        var staging = current + ".moving";
        var files = Files.Where(f => File.Exists(Path.Combine(old, f))).ToList();
        if (!Try(() =>
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
                Directory.CreateDirectory(staging);
                foreach (var file in files)
                {
                    File.Copy(Path.Combine(old, file), Path.Combine(staging, file));
                }
                Directory.Move(staging, current);
            }))
        {
            return false;
        }

        foreach (var file in files)
        {
            Try(() => File.Delete(Path.Combine(old, file)));
        }
        return true;
    }

    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
