using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Haul.Core.Plugins;
using Haul.Core.Settings;
using Haul.Core.Util;

namespace Haul.Core.Video;

/// <summary>Runs a program and passes on each line it writes; replaceable for tests.</summary>
public interface IToolProcess
{
    /// <summary>Runs <paramref name="exe"/> until it exits (or is cancelled, which ends it and what it started). Returns its exit code.</summary>
    /// <param name="onLine">Each line, and whether it came from the error stream.</param>
    Task<int> RunAsync(string exe, IReadOnlyList<string> arguments, Action<string, bool> onLine, CancellationToken cancellationToken);
}

/// <summary>Runs a real program, hidden, reading its output as UTF-8.</summary>
public sealed class ToolProcess : IToolProcess
{
    public async Task<int> RunAsync(string exe, IReadOnlyList<string> arguments, Action<string, bool> onLine, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["PYTHONUTF8"] = "1";

        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                onLine(e.Data, false);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                onLine(e.Data, true);
            }
        };
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true); // yt-dlp runs FFmpeg too
            }
            catch (InvalidOperationException)
            {
                // already gone
            }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        process.WaitForExit(); // the last lines of output
        return process.ExitCode;
    }
}

/// <summary>What Haul asks yt-dlp, and how it reads the answers.</summary>
public static partial class YtDlp
{
    public const string Handler = "yt-dlp";

    /// <summary>The options that pick the format for a quality setting. Without FFmpeg only files that already hold both video and sound can be used.</summary>
    public static List<string> FormatArguments(VideoQuality quality, bool hasFfmpeg)
    {
        if (quality == VideoQuality.AudioOnly)
        {
            return ["-f", "ba[ext=m4a]/ba/b", "-S", "ext:m4a"];
        }

        var height = quality switch
        {
            VideoQuality.P2160 => "res:2160,",
            VideoQuality.P1440 => "res:1440,",
            VideoQuality.P1080 => "res:1080,",
            VideoQuality.P720 => "res:720,",
            VideoQuality.P480 => "res:480,",
            _ => "res,",
        };
        // MP4 with H.264 and AAC where the site has it at that resolution, so the file plays everywhere
        // (higher resolutions often come only as VP9 or AV1, which the resolution wins over).
        return hasFfmpeg
            ? ["-f", "bv*+ba/b", "-S", height + "vcodec:h264,ext:mp4:m4a", "--merge-output-format", "mp4"]
            : ["-f", "b", "-S", height + "vcodec:h264,ext:mp4:m4a"];
    }

    /// <summary>The extension a download of this quality usually ends up with (yt-dlp says the real one when it's done).</summary>
    public static string ExtensionFor(VideoQuality quality) => quality == VideoQuality.AudioOnly ? ".m4a" : ".mp4";

    /// <summary>Options every run gets: no user config, no playlist from a video's link, a plain answer.</summary>
    public static readonly string[] CommonArguments = ["--ignore-config", "--no-playlist", "--no-warnings"];

    /// <summary>The links behind what <c>yt-dlp -J --flat-playlist</c> said about a video, playlist or channel.</summary>
    /// <param name="nested">Playlists inside it (a channel's tabs), to be asked about in turn.</param>
    public static IReadOnlyList<ResolvedLink> ReadInfo(string json, VideoQuality quality, out IReadOnlyList<Uri> nested, string? package = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var links = new List<ResolvedLink>();
        var playlists = new List<Uri>();
        var extension = ExtensionFor(quality);

        if (Text(root, "_type") is "playlist" or "multi_video" && root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            var name = package ?? Text(root, "title") ?? Text(root, "id") ?? "Videos";
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || WebUrl(entry) is not { } url)
                {
                    continue;
                }
                if (Text(entry, "_type") == "playlist" || Text(entry, "ie_key") is { } key && key.EndsWith("Tab", StringComparison.Ordinal))
                {
                    playlists.Add(url);
                    continue;
                }
                links.Add(new ResolvedLink(url)
                {
                    FileName = NameFor(entry, extension),
                    Size = SizeOf(entry),
                    Package = name,
                    Handler = Handler,
                });
            }
        }
        else if (WebUrl(root) is { } url)
        {
            links.Add(new ResolvedLink(url)
            {
                FileName = NameFor(root, extension),
                Size = SizeOf(root),
                Package = package ?? Text(root, "uploader") ?? Text(root, "channel") ?? Text(root, "extractor_key") ?? "Videos",
                Handler = Handler,
            });
        }

        nested = playlists;
        return links;
    }

    /// <summary>A file name from a video's title (and id, when there's no title).</summary>
    public static string NameFor(JsonElement video, string extension)
    {
        var title = Text(video, "title") ?? Text(video, "id") ?? "video";
        if (title.Length > 150)
        {
            title = title[..150].TrimEnd();
        }
        return FileNames.Sanitize(title + extension, "video" + extension);
    }

    /// <summary>The bytes the chosen format(s) will take, when the site says; -1 otherwise.</summary>
    public static long SizeOf(JsonElement video)
    {
        if (video.TryGetProperty("requested_formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
        {
            long sum = 0;
            foreach (var format in formats.EnumerateArray())
            {
                var size = Number(format, "filesize") ?? Number(format, "filesize_approx");
                if (size is not > 0)
                {
                    return -1;
                }
                sum += size.Value;
            }
            return sum > 0 ? sum : -1;
        }
        return Number(video, "filesize") ?? Number(video, "filesize_approx") ?? -1;
    }

    /// <summary>The progress line Haul asks yt-dlp for, tab-separated so titles can't confuse it.</summary>
    public const string ProgressTemplate =
        "download:HAUL\t%(info.format_id)s\t%(progress.downloaded_bytes)s\t%(progress.total_bytes)s\t%(progress.total_bytes_estimate)s\t%(progress.speed)s";

    /// <summary>The line yt-dlp prints with the finished file's path.</summary>
    public const string FileTemplate = "after_move:HAULFILE\t%(filepath)s";

    public sealed record Progress(string Format, long Downloaded, long Total, double Speed);

    /// <summary>A progress line, or null for any other line.</summary>
    public static Progress? ReadProgress(string line)
    {
        var parts = line.Split('\t');
        if (parts.Length < 6 || parts[0] != "HAUL")
        {
            return null;
        }
        var total = Long(parts[3]);
        return new Progress(parts[1], Math.Max(0, Long(parts[2])), total > 0 ? total : Long(parts[4]),
            double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) ? speed : 0);
    }

    /// <summary>The finished file's path from its line, or null for any other line.</summary>
    public static string? ReadFile(string line) => line.StartsWith("HAULFILE\t", StringComparison.Ordinal) ? line[9..].Trim() : null;

    /// <summary>"ERROR: [youtube] abc: Video unavailable" → "Video unavailable", with whether trying again can't help.</summary>
    /// <param name="hasFfmpeg">Whether FFmpeg was there: without it, a video that only comes as separate streams can't be had.</param>
    public static (string Message, bool Permanent) Explain(IEnumerable<string> errorLines, bool hasFfmpeg = true)
    {
        var error = errorLines.LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal));
        if (error is null)
        {
            return ("yt-dlp stopped without saying why.", false);
        }

        var message = ErrorPrefix().Replace(error, "").Trim();
        if (message.Contains("not a bot", StringComparison.OrdinalIgnoreCase))
        {
            return ("The site wants a sign-in to show this isn't a bot. Haul doesn't get around that; try again later.", true);
        }
        if (!hasFfmpeg && message.StartsWith("Requested format is not available", StringComparison.OrdinalIgnoreCase))
        {
            return ("This video only comes as separate video and sound, which FFmpeg joins. Get FFmpeg in Settings > Video sites (or choose Sound only).", true);
        }
        if (message.StartsWith("Unsupported URL", StringComparison.OrdinalIgnoreCase))
        {
            return ("yt-dlp doesn't know this site or kind of link.", true);
        }
        var permanent = PermanentError().IsMatch(message);
        return (message.Length > 300 ? message[..300] + "…" : message, permanent);
    }

    /// <summary>"ERROR: " and "[site] id: " (or just "[download] ").</summary>
    [GeneratedRegex(@"^ERROR:\s*(\[[^\]]+\]\s*([^:\s]+:\s*)?)?")]
    private static partial Regex ErrorPrefix();

    [GeneratedRegex(@"unavailable|private|removed|deleted|members|sign in|log in|age|not available in your country|geo|copyright|does not exist|not found|404|no video formats|is not a valid URL", RegexOptions.IgnoreCase)]
    private static partial Regex PermanentError();

    private static Uri? WebUrl(JsonElement video)
    {
        foreach (var name in new[] { "webpage_url", "url", "original_url" })
        {
            if (Text(video, name) is { } text && Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            {
                return uri;
            }
        }
        return null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static long? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number > 0 ? (long)number : null;

    private static long Long(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= 0 ? (long)value : -1;
}
