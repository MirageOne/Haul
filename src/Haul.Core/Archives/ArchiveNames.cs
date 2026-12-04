using System.Text.RegularExpressions;

namespace Haul.Core.Archives;

public enum ArchiveFormat
{
    Zip,
    Rar,
    SevenZip,
    Tar,
    TarGz,
}

/// <summary>
/// What a file name says about an archive: its format, which set of volumes it belongs to
/// (<see cref="Key"/>), and its place in that set (<see cref="Index"/>, 0 for the first one read).
/// </summary>
public sealed record ArchiveName(string BaseName, ArchiveFormat Format, string Key, int Index);

/// <summary>Recognizes archives and multi-part archive sets by their file names.</summary>
public static partial class ArchiveNames
{
    // name.part01.rar
    [GeneratedRegex(@"^(?<base>.+)\.part(?<n>\d{1,4})\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex RarPart();

    // name.r00 (follows name.rar)
    [GeneratedRegex(@"^(?<base>.+)\.r(?<n>\d{2,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex RarOld();

    // name.7z.001, name.zip.001, name.rar.001: one archive cut into pieces
    [GeneratedRegex(@"^(?<base>.+)\.(?<ext>7z|zip|rar)\.(?<n>\d{3})$", RegexOptions.IgnoreCase)]
    private static partial Regex Split();

    // name.z01 (comes before name.zip, which is the last volume)
    [GeneratedRegex(@"^(?<base>.+)\.z(?<n>\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex ZipPart();

    public static ArchiveName? Parse(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        Match m;
        if ((m = RarPart().Match(fileName)).Success)
        {
            var b = m.Groups["base"].Value;
            return new(b, ArchiveFormat.Rar, Key(b, "part.rar"), int.Parse(m.Groups["n"].Value) - 1);
        }

        if ((m = Split().Match(fileName)).Success)
        {
            var b = m.Groups["base"].Value;
            var ext = m.Groups["ext"].Value.ToLowerInvariant();
            var format = ext switch { "7z" => ArchiveFormat.SevenZip, "zip" => ArchiveFormat.Zip, _ => ArchiveFormat.Rar };
            return new(b, format, Key(b, ext + ".nnn"), int.Parse(m.Groups["n"].Value) - 1);
        }

        if ((m = RarOld().Match(fileName)).Success)
        {
            var b = m.Groups["base"].Value;
            return new(b, ArchiveFormat.Rar, Key(b, "rar"), int.Parse(m.Groups["n"].Value) + 1);
        }

        if ((m = ZipPart().Match(fileName)).Success)
        {
            var b = m.Groups["base"].Value;
            return new(b, ArchiveFormat.Zip, Key(b, "zip"), int.Parse(m.Groups["n"].Value) - 1);
        }

        var lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz") || lower.EndsWith(".tgz"))
        {
            var b = fileName[..^(lower.EndsWith(".tgz") ? 4 : 7)];
            return new(b, ArchiveFormat.TarGz, Key(b, "tgz"), 0);
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem.Length == 0)
        {
            return null;
        }

        return Path.GetExtension(lower) switch
        {
            ".rar" => new(stem, ArchiveFormat.Rar, Key(stem, "rar"), 0),
            ".7z" => new(stem, ArchiveFormat.SevenZip, Key(stem, "7z"), 0),
            ".zip" => new(stem, ArchiveFormat.Zip, Key(stem, "zip"), ZipLast),
            ".tar" => new(stem, ArchiveFormat.Tar, Key(stem, "tar"), 0),
            _ => null,
        };
    }

    /// <summary>A split zip's ".zip" file holds the end of the archive, so it is read last.</summary>
    private const int ZipLast = int.MaxValue;

    private static string Key(string baseName, string style) => baseName.ToLowerInvariant() + "|" + style;

    /// <summary>The volumes of the set <paramref name="filePath"/> belongs to that are on disk, in reading order.</summary>
    public static IReadOnlyList<string> FindVolumes(string filePath)
    {
        var name = Parse(Path.GetFileName(filePath));
        var directory = Path.GetDirectoryName(filePath);
        if (name is null || directory is null || !Directory.Exists(directory))
        {
            return File.Exists(filePath) ? [filePath] : [];
        }

        return VolumesIn(directory, name.Key);
    }

    public static IReadOnlyList<string> VolumesIn(string directory, string key)
    {
        var volumes = new List<(int Index, string Path)>();
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (Parse(System.IO.Path.GetFileName(path)) is { } other && other.Key == key)
            {
                volumes.Add((other.Index, path));
            }
        }

        return [.. volumes.OrderBy(v => v.Index).Select(v => v.Path)];
    }

    /// <summary>
    /// Whether the indexes form an unbroken run from the first volume. A set with gaps is missing parts.
    /// </summary>
    public static bool HasGaps(IEnumerable<string> volumePaths)
    {
        var indexes = volumePaths
            .Select(p => Parse(Path.GetFileName(p))?.Index ?? -1)
            .Where(i => i != ZipLast)
            .Order()
            .ToList();
        for (var i = 0; i < indexes.Count; i++)
        {
            if (indexes[i] != i)
            {
                return true;
            }
        }
        return false;
    }
}
