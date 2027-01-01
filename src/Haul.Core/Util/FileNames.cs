using System.Net.Http.Headers;
using System.Text;

namespace Haul.Core.Util;

public static class FileNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Makes a string safe to use as a Windows file or folder name.</summary>
    public static string Sanitize(string? name, string fallback = "download")
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.Trim())
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 || char.IsControl(c) ? '_' : c);
        }

        var result = sb.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length == 0)
        {
            return fallback;
        }

        if (Reserved.Contains(Path.GetFileNameWithoutExtension(result)))
        {
            result = "_" + result;
        }

        if (result.Length > 200)
        {
            var ext = Path.GetExtension(result);
            result = result[..(200 - ext.Length)] + ext;
        }

        return result;
    }

    /// <summary>File name from a Content-Disposition header, if it carries one.</summary>
    public static string? FromContentDisposition(ContentDispositionHeaderValue? header)
    {
        var name = header?.FileNameStar ?? header?.FileName;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        name = name.Trim().Trim('"');
        return Path.GetFileName(name.Replace('\\', '/').Split('/').Last());
    }

    /// <summary>The last path segment of a URL, decoded.</summary>
    public static string? FromUrl(Uri uri)
    {
        var segment = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(segment))
        {
            return null;
        }

        try
        {
            return Uri.UnescapeDataString(segment);
        }
        catch (UriFormatException)
        {
            return segment;
        }
    }

    /// <summary>
    /// Returns a path in <paramref name="directory"/> that is not taken by an existing file or by
    /// one of <paramref name="reserved"/>: "file.zip", then "file (2).zip", "file (3).zip"…
    /// </summary>
    public static string MakeUnique(string directory, string fileName, Func<string, bool>? reserved = null, bool ignoreEmpty = false)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var candidate = fileName;
        for (var i = 2; Taken(candidate); i++)
        {
            candidate = $"{stem} ({i}){ext}";
        }
        return candidate;

        bool Taken(string name)
        {
            var full = Path.Combine(directory, name);
            return File.Exists(full) && !(ignoreEmpty && new FileInfo(full).Length == 0) || Directory.Exists(full) || File.Exists(full + ".haulpart") || reserved?.Invoke(full) == true;
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "—";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value:0.##} {units[unit]}";
    }

    public static string FormatSpeed(double bytesPerSecond) =>
        bytesPerSecond < 1 ? "" : FormatBytes((long)bytesPerSecond) + "/s";

    public static string FormatDuration(TimeSpan? span)
    {
        if (span is not { } t || t.TotalSeconds < 0 || t.TotalDays > 99)
        {
            return "";
        }

        if (t.TotalHours >= 1)
        {
            return $"{(int)t.TotalHours}h {t.Minutes}m";
        }

        return t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds}s" : $"{Math.Max(1, t.Seconds)}s";
    }
}
