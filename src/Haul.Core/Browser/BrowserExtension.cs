using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Haul.Core.Browser;

/// <summary>Which browsers an unpacked copy of the extension is for.</summary>
public enum BrowserFamily
{
    /// <summary>Edge, Chrome, Brave, Opera, Vivaldi.</summary>
    Chromium,

    Firefox,
}

/// <summary>The Haul browser extension, built into Haul, to be unpacked where a browser can load it.</summary>
public static class BrowserExtension
{
    private const string Prefix = "BrowserExtension/";

    /// <summary>Its files, by relative path (forward slashes).</summary>
    public static IReadOnlyList<string> Files => [.. typeof(BrowserExtension).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) || n.StartsWith("BrowserExtension\\", StringComparison.Ordinal))
        .Select(n => n[Prefix.Length..].Replace('\\', '/'))];

    /// <summary>
    /// Writes the extension for <paramref name="family"/> into <paramref name="directory"/> (replacing an older
    /// copy) and returns it. A browser that loaded it from there picks up the new version when it reloads it.
    /// </summary>
    public static string ExtractTo(string directory, BrowserFamily family = BrowserFamily.Chromium)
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
            if (relative == "manifest.json")
            {
                File.WriteAllText(target, ManifestFor(new StreamReader(source).ReadToEnd(), family));
                continue;
            }
            using var output = File.Create(target);
            source.CopyTo(output);
        }
        return full;
    }

    /// <summary>
    /// Writes the zip to upload to a store: the Edge Add-ons store and the Chrome Web Store for
    /// <see cref="BrowserFamily.Chromium"/>, Firefox Add-ons for <see cref="BrowserFamily.Firefox"/>. The stores
    /// give the extension its ID, and the Chrome Web Store refuses a manifest with a key, so the key goes.
    /// </summary>
    public static void WriteStorePackage(string zipPath, BrowserFamily family)
    {
        var assembly = typeof(BrowserExtension).Assembly;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("BrowserExtension", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var relative = name[Prefix.Length..].Replace('\\', '/');
            var entry = zip.CreateEntry(relative, CompressionLevel.Optimal);
            using var source = assembly.GetManifestResourceStream(name)!;
            using var output = entry.Open();
            if (relative == "manifest.json")
            {
                var manifest = JsonNode.Parse(ManifestFor(new StreamReader(source).ReadToEnd(), family))!.AsObject();
                manifest.Remove("key");
                using var writer = new StreamWriter(output);
                writer.Write(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                continue;
            }
            source.CopyTo(output);
        }
    }

    /// <summary>
    /// The manifest as one family of browsers wants it. The one in the source folder works in both (with
    /// warnings); each copy Haul unpacks drops what its browser doesn't use: Chromium the Firefox settings and
    /// background scripts, Firefox the key that fixes the extension's Chromium ID, and the service worker.
    /// </summary>
    public static string ManifestFor(string json, BrowserFamily family)
    {
        var manifest = JsonNode.Parse(json)!.AsObject();
        var background = manifest["background"]?.AsObject();
        if (family == BrowserFamily.Chromium)
        {
            manifest.Remove("browser_specific_settings");
            background?.Remove("scripts");
        }
        else
        {
            manifest.Remove("key");
            background?.Remove("service_worker");
        }
        return manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
