using Haul.Core.Archives;

namespace Haul.Core.Util;

/// <summary>The folder each type of file goes to when downloads are sorted by type.</summary>
public static class FileKinds
{
    private static readonly Dictionary<string, string[]> Extensions = new()
    {
        ["Videos"] = [".mp4", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".m4v", ".mpg", ".mpeg", ".flv", ".ts", ".m2ts", ".3gp", ".ogv",
            ".srt", ".ass", ".ssa", ".vtt", ".sub"], // subtitles stay with their film
        ["Music"] = [".mp3", ".flac", ".wav", ".ogg", ".m4a", ".aac", ".opus", ".wma", ".aiff", ".alac", ".mid", ".m4b"],
        ["Pictures"] = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".svg", ".heic", ".avif", ".tif", ".tiff", ".psd", ".raw", ".cr2", ".nef"],
        ["Documents"] = [".pdf", ".doc", ".docx", ".odt", ".rtf", ".txt", ".md", ".epub", ".mobi", ".azw3", ".xls", ".xlsx", ".ods", ".csv", ".ppt", ".pptx", ".odp"],
        ["Programs"] = [".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".apk", ".jar", ".deb", ".rpm", ".appimage", ".dmg", ".iso", ".img"],
        ["Archives"] = [".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".xz", ".bz2", ".zst", ".cab", ".lzh"],
    };

    private static readonly Dictionary<string, string> ByExtension = Extensions
        .SelectMany(k => k.Value.Select(e => (Extension: e, Folder: k.Key)))
        .ToDictionary(e => e.Extension, e => e.Folder, StringComparer.OrdinalIgnoreCase);

    /// <summary>"Videos", "Documents"…, or null for a type without a folder: it stays in the download folder.</summary>
    public static string? FolderFor(string fileName) =>
        ArchiveNames.Parse(fileName) is not null ? "Archives" : ByExtension.GetValueOrDefault(Path.GetExtension(fileName));

    /// <summary>
    /// The folder a download would be in without sorting: "Downloads\Videos\Film" → "Downloads\Film". Files that
    /// belong together (an archive and its checksum file) are told by this, as sorting may part them.
    /// </summary>
    public static string Unsorted(string directory, string root)
    {
        var relative = Path.GetRelativePath(root, directory);
        var first = relative.Split(Path.DirectorySeparatorChar)[0];
        return Path.TrimEndingDirectorySeparator(Extensions.Keys.Contains(first, StringComparer.OrdinalIgnoreCase)
            ? Path.Combine(root, relative[first.Length..].TrimStart(Path.DirectorySeparatorChar))
            : directory);
    }
}
