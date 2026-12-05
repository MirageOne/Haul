using System.Globalization;
using System.Text;
using System.Text.Json;
using Haul.Core.Util;

namespace Haul.Core.Video;

/// <summary>What a finished video or song can be turned into.</summary>
public enum ConvertKind
{
    /// <summary>MP4 with H.264 video and AAC sound, which plays in every app and on every device.</summary>
    Mp4,

    /// <summary>The same, at most 720 pixels high and more compressed.</summary>
    Smaller,

    /// <summary>Only the sound, as MP3.</summary>
    Mp3,

    /// <summary>Only the sound, as M4A (AAC).</summary>
    M4a,
}

/// <summary>What ffprobe says about a file.</summary>
public sealed record MediaInfo(string? VideoCodec, string? PixelFormat, int Height, string? AudioCodec, TimeSpan Duration, string Format)
{
    public bool HasVideo => VideoCodec is not null;

    public bool HasAudio => AudioCodec is not null;
}

/// <summary>A file Haul can't convert (no FFmpeg, nothing in it to convert, FFmpeg failed).</summary>
public sealed class ConvertException(string message) : Exception(message);

/// <summary>
/// Converts finished downloads with FFmpeg: to MP4 that plays everywhere (copying the streams that already
/// fit and re-encoding only the rest), to a smaller 720p MP4, or to just the sound.
/// </summary>
public sealed class Converter(VideoTools tools, IToolProcess? process = null)
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".m4v", ".flv", ".ts", ".mts", ".m2ts", ".mpg", ".mpeg", ".3gp", ".ogv",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".opus", ".ogg", ".oga", ".flac", ".wav", ".wma", ".webm", ".mka", ".alac", ".aiff",
    };

    private readonly IToolProcess _process = process ?? new ToolProcess();

    /// <summary>Whether FFmpeg (and ffprobe beside it) is there to convert with.</summary>
    public bool IsAvailable => tools.Ffmpeg is { } ffmpeg && File.Exists(ProbeFor(ffmpeg));

    /// <summary>Whether the file's name says it's a video.</summary>
    public static bool IsVideo(string fileName) => VideoExtensions.Contains(Path.GetExtension(fileName));

    /// <summary>Whether the file's name says it's a video or a song.</summary>
    public static bool IsMedia(string fileName) => IsVideo(fileName) || AudioExtensions.Contains(Path.GetExtension(fileName));

    /// <summary>The kinds a file can be converted to, judging by its name.</summary>
    public static IReadOnlyList<ConvertKind> KindsFor(string fileName) =>
        IsVideo(fileName) ? [ConvertKind.Mp4, ConvertKind.Smaller, ConvertKind.Mp3, ConvertKind.M4a]
        : IsMedia(fileName) ? [ConvertKind.Mp3, ConvertKind.M4a]
        : [];

    public static string Describe(ConvertKind kind) => kind switch
    {
        ConvertKind.Mp4 => "MP4 that plays everywhere",
        ConvertKind.Smaller => "Smaller MP4 (720p)",
        ConvertKind.Mp3 => "Sound only (MP3)",
        _ => "Sound only (M4A)",
    };

    /// <summary>ffprobe beside FFmpeg ("C:\x\ffmpeg.exe" → "C:\x\ffprobe.exe").</summary>
    private static string ProbeFor(string ffmpeg) => Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");

    /// <summary>Reads the codecs, height and length of a file with ffprobe.</summary>
    public async Task<MediaInfo> ProbeAsync(string file, CancellationToken cancellationToken)
    {
        var ffmpeg = tools.Ffmpeg ?? throw new ConvertException("Converting needs FFmpeg. Get it in Settings > Video sites.");
        var output = new StringBuilder();
        var errors = new List<string>();
        var exit = await _process.RunAsync(ProbeFor(ffmpeg),
            ["-v", "error", "-print_format", "json", "-show_streams", "-show_format", "--", file],
            (line, isError) =>
            {
                lock (output)
                {
                    if (isError)
                    {
                        errors.Add(line);
                    }
                    else
                    {
                        output.AppendLine(line);
                    }
                }
            }, cancellationToken).ConfigureAwait(false);

        if (exit != 0)
        {
            throw new ConvertException("FFmpeg can't read this file" + (errors.Count > 0 ? ": " + Trim(errors[^1].Replace(file + ": ", "", StringComparison.OrdinalIgnoreCase)) : "."));
        }
        return ReadProbe(output.ToString());
    }

    /// <summary>The first video (not cover art) and first sound stream from ffprobe's JSON.</summary>
    public static MediaInfo ReadProbe(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? video = null, pixels = null, audio = null;
        var height = 0;
        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var type = Text(stream, "codec_type");
                var attached = stream.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var a)
                    && a.ValueKind == JsonValueKind.Number && a.GetInt32() == 1;
                if (type == "video" && video is null && !attached)
                {
                    video = Text(stream, "codec_name") ?? "unknown";
                    pixels = Text(stream, "pix_fmt");
                    height = stream.TryGetProperty("height", out var h) && h.TryGetInt32(out var value) ? value : 0;
                }
                else if (type == "audio" && audio is null)
                {
                    audio = Text(stream, "codec_name") ?? "unknown";
                }
            }
        }

        var duration = TimeSpan.Zero;
        var format = "";
        if (root.TryGetProperty("format", out var f))
        {
            format = Text(f, "format_name") ?? "";
            if (Text(f, "duration") is { } text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            {
                duration = TimeSpan.FromSeconds(seconds);
            }
        }
        return new MediaInfo(video, pixels, height, audio, duration, format);
    }

    /// <summary>
    /// FFmpeg's options for the streams and the output format, or null when the file already is what was asked
    /// for (an H.264/AAC MP4 asked to become an MP4, say).
    /// </summary>
    public static List<string>? Plan(MediaInfo info, ConvertKind kind, string inputName)
    {
        var extension = Path.GetExtension(inputName);
        switch (kind)
        {
            case ConvertKind.Mp4:
            {
                if (!info.HasVideo)
                {
                    throw new ConvertException("There's no video in this file to make an MP4 of. Choose Sound only.");
                }
                var copyVideo = info.VideoCodec == "h264" && info.PixelFormat is null or "yuv420p" or "yuvj420p";
                var copyAudio = !info.HasAudio || info.AudioCodec == "aac";
                if (copyVideo && copyAudio && info.Format.Contains("mp4", StringComparison.Ordinal)
                    && extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                List<string> arguments = ["-map", "0:v:0", "-map", "0:a:0?"];
                arguments.AddRange(copyVideo
                    ? ["-c:v", "copy"]
                    : ["-c:v", "libx264", "-preset", "medium", "-crf", "20", "-pix_fmt", "yuv420p", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"]);
                arguments.AddRange(copyAudio ? ["-c:a", "copy"] : ["-c:a", "aac", "-b:a", "192k"]);
                arguments.AddRange(["-movflags", "+faststart", "-f", "mp4"]);
                return arguments;
            }

            case ConvertKind.Smaller:
                if (!info.HasVideo)
                {
                    throw new ConvertException("There's no video in this file to make smaller.");
                }
                return
                [
                    "-map", "0:v:0", "-map", "0:a:0?",
                    "-c:v", "libx264", "-preset", "medium", "-crf", "26", "-pix_fmt", "yuv420p",
                    "-vf", "scale=-2:'trunc(min(720,ih)/2)*2'",
                    "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", "-f", "mp4",
                ];

            case ConvertKind.Mp3:
                if (!info.HasAudio)
                {
                    throw new ConvertException("There's no sound in this file.");
                }
                if (info.AudioCodec == "mp3" && !info.HasVideo && extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                return info.AudioCodec == "mp3"
                    ? ["-map", "0:a:0", "-vn", "-c:a", "copy", "-f", "mp3"]
                    : ["-map", "0:a:0", "-vn", "-c:a", "libmp3lame", "-q:a", "2", "-f", "mp3"];

            default:
                if (!info.HasAudio)
                {
                    throw new ConvertException("There's no sound in this file.");
                }
                if (info.AudioCodec == "aac" && !info.HasVideo && extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                return info.AudioCodec == "aac"
                    ? ["-map", "0:a:0", "-vn", "-c:a", "copy", "-movflags", "+faststart", "-f", "mp4"]
                    : ["-map", "0:a:0", "-vn", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", "-f", "mp4"];
        }
    }

    /// <summary>The converted file's name: "Clip.webm" → "Clip.mp4", "Clip.mp4" → "Clip (H.264).mp4", "Clip (720p).mp4".</summary>
    public static string OutputName(string inputName, ConvertKind kind)
    {
        var stem = Path.GetFileNameWithoutExtension(inputName);
        var (suffix, extension) = kind switch
        {
            ConvertKind.Mp4 => ("", ".mp4"),
            ConvertKind.Smaller => (" (720p)", ".mp4"),
            ConvertKind.Mp3 => ("", ".mp3"),
            _ => ("", ".m4a"),
        };
        var name = stem + suffix + extension;
        if (name.Equals(inputName, StringComparison.OrdinalIgnoreCase))
        {
            name = stem + (kind == ConvertKind.Mp4 ? " (H.264)" : " (converted)") + extension;
        }
        return FileNames.Sanitize(name, "converted" + extension);
    }

    /// <summary>
    /// Converts <paramref name="input"/> into <paramref name="temporary"/>. Returns false when there was nothing
    /// to do. The temporary file is deleted if it fails or is cancelled.
    /// </summary>
    public async Task<bool> ConvertAsync(string input, ConvertKind kind, string temporary, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var ffmpeg = tools.Ffmpeg ?? throw new ConvertException("Converting needs FFmpeg. Get it in Settings > Video sites.");
        if (!File.Exists(ProbeFor(ffmpeg)))
        {
            throw new ConvertException("Converting needs ffprobe, which isn't beside FFmpeg. Get FFmpeg in Settings > Video sites.");
        }
        var info = await ProbeAsync(input, cancellationToken).ConfigureAwait(false);
        if (Plan(info, kind, input) is not { } plan)
        {
            return false;
        }

        List<string> arguments = ["-hide_banner", "-nostdin", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-y", "-i", input];
        arguments.AddRange(plan);
        arguments.Add(temporary);

        var errors = new List<string>();
        var total = info.Duration.Ticks / 10.0; // microseconds
        int exit;
        try
        {
            exit = await _process.RunAsync(ffmpeg, arguments, (line, isError) =>
            {
                if (isError)
                {
                    lock (errors)
                    {
                        errors.Add(line);
                    }
                }
                else if (ReadProgress(line) is { } done && total > 0)
                {
                    progress?.Report(Math.Clamp(done / total, 0, 1));
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }

        if (exit != 0 || !File.Exists(temporary))
        {
            TryDelete(temporary);
            var reason = errors.LastOrDefault(e => !string.IsNullOrWhiteSpace(e));
            throw new ConvertException("FFmpeg couldn't convert it" + (reason is null ? "." : ": " + Trim(reason.Replace(input + ": ", "", StringComparison.OrdinalIgnoreCase))));
        }
        progress?.Report(1);
        return true;
    }

    /// <summary>Microseconds done from a "-progress" line ("out_time_us=1234567"), or null for any other line.</summary>
    public static double? ReadProgress(string line)
    {
        foreach (var key in new[] { "out_time_us=", "out_time_ms=" }) // both are microseconds
        {
            if (line.StartsWith(key, StringComparison.Ordinal)
                && double.TryParse(line.AsSpan(key.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= 0)
            {
                return value;
            }
        }
        return null;
    }

    private static string Trim(string message)
    {
        message = message.Trim();
        return message.Length > 300 ? message[..300] + "…" : message;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
}
