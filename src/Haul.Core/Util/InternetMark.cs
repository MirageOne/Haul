using System.Text;

namespace Haul.Core.Util;

/// <summary>
/// Windows' "Mark of the Web": a note kept with a file that it came from the internet, as browsers leave on
/// their downloads. SmartScreen checks marked programs before they first run, and Office opens marked documents
/// in Protected View. Disks that can't hold it (FAT, exFAT) simply go without.
/// </summary>
public static class InternetMark
{
    private const string Stream = ":Zone.Identifier";

    /// <summary>Marks a downloaded file. Files from this PC or a plain intranet name ("nas") are left alone, as Windows does.</summary>
    public static void Set(string path, string url, string? referrer = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.IsLoopback || !uri.Host.Contains('.') && !uri.Host.Contains(':'))
        {
            return;
        }

        var text = new StringBuilder("[ZoneTransfer]\r\nZoneId=3\r\n");
        if (Uri.TryCreate(referrer, UriKind.Absolute, out var from))
        {
            text.Append("ReferrerUrl=").Append(Plain(from)).Append("\r\n");
        }
        text.Append("HostUrl=").Append(Plain(uri)).Append("\r\n");
        Write(path, text.ToString());
    }

    /// <summary>The file's mark, or null when it has none.</summary>
    public static string? Read(string path)
    {
        try
        {
            return OperatingSystem.IsWindows() && File.Exists(path + Stream) ? File.ReadAllText(path + Stream) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Gives every file in a folder the mark of the archive they came out of.</summary>
    public static void CopyToFolder(string archive, string folder)
    {
        if (Read(archive) is not { } mark)
        {
            return;
        }
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            Write(file, mark);
        }
    }

    /// <summary>The address without sign-in details, query or fragment: those can hold keys (MEGA's, signed links').</summary>
    private static string Plain(Uri uri) => uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);

    private static void Write(string path, string mark)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            // Adding the mark counts as changing the file; its own date is worth keeping.
            var modified = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path + Stream, mark);
            File.SetLastWriteTimeUtc(path, modified);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // The disk can't hold marks, or the file is read-only: the download itself is fine.
        }
    }
}
