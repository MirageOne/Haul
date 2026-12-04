namespace Haul.Core.Browser;

/// <summary>The Haul browser extension, built into Haul, to be unpacked where a browser can load it.</summary>
public static class BrowserExtension
{
    private const string Prefix = "BrowserExtension/";

    /// <summary>Its files, by relative path (forward slashes).</summary>
    public static IReadOnlyList<string> Files => [.. typeof(BrowserExtension).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) || n.StartsWith("BrowserExtension\\", StringComparison.Ordinal))
        .Select(n => n[Prefix.Length..].Replace('\\', '/'))];

    /// <summary>
    /// Writes the extension into <paramref name="directory"/> (replacing an older copy) and returns it. A browser
    /// that loaded it from there picks up the new version when it reloads the extension.
    /// </summary>
    public static string ExtractTo(string directory)
    {
        var assembly = typeof(BrowserExtension).Assembly;
        var full = Path.GetFullPath(directory);
        Directory.CreateDirectory(full);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("BrowserExtension", StringComparison.Ordinal)))
        {
            var relative = name[Prefix.Length..].Replace('\\', '/');
            var target = Path.GetFullPath(Path.Combine(full, relative));
            if (!target.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = assembly.GetManifestResourceStream(name)!;
            using var output = File.Create(target);
            source.CopyTo(output);
        }
        return full;
    }
}
