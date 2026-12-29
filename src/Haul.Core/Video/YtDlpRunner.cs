using System.Globalization;
using Haul.Core.Downloads;
using Haul.Core.Settings;
using Haul.Core.Util;

namespace Haul.Core.Video;

/// <summary>
/// Downloads videos with yt-dlp, which fetches the streams (and joins video and sound with FFmpeg). Its
/// unfinished files stay in a folder of their own under Haul's data folder until it's done, so pausing and
/// resuming carry on where it stopped, and removing the download clears them.
/// </summary>
public sealed class YtDlpRunner(VideoTools tools, Func<HaulSettings> settings, string partsDirectory, IToolProcess? process = null) : IDownloadRunner
{
    private readonly IToolProcess _process = process ?? new ToolProcess();

    public bool CanRun(DownloadItem item) => item.Handler == YtDlp.Handler;

    /// <summary>Where an item's unfinished files go.</summary>
    public string PartsFor(DownloadItem item) => Path.Combine(partsDirectory, item.Id.ToString("N"));

    public async Task RunAsync(DownloadItem item, DownloadOptions options, CancellationToken cancellationToken)
    {
        var exe = tools.YtDlp ?? throw new PermanentDownloadException("Video downloads need yt-dlp. Get it in Settings > Video sites.");
        var current = settings();
        var ffmpeg = tools.Ffmpeg;
        var parts = PartsFor(item);
        Directory.CreateDirectory(parts);
        Directory.CreateDirectory(item.Directory);

        var arguments = new List<string>(YtDlp.CommonArguments);
        arguments.AddRange(YtDlp.FormatArguments(current.VideoQuality, ffmpeg is not null));
        arguments.AddRange(
        [
            "--no-mtime", "--newline", "--progress", "--no-simulate",
            "--progress-template", YtDlp.ProgressTemplate,
            "--print", YtDlp.FileTemplate,
            "-P", "home:" + item.Directory,
            "-P", "temp:" + parts,
            // The name Haul chose, with the extension the download really gets ('%' is yt-dlp's template marker).
            "-o", Path.GetFileNameWithoutExtension(item.FileName).Replace("%", "%%", StringComparison.Ordinal) + ".%(ext)s",
            "-N", Math.Clamp(options.MaxConnections, 1, 16).ToString(CultureInfo.InvariantCulture),
        ]);
        var limit = item.SpeedLimitKBps ?? (current.SpeedLimitKBps > 0 ? current.SpeedLimitKBps : null);
        if (limit is > 0)
        {
            arguments.AddRange(["--limit-rate", limit.Value.ToString(CultureInfo.InvariantCulture) + "K"]);
        }
        if (ffmpeg is not null)
        {
            arguments.AddRange(["--ffmpeg-location", ffmpeg]);
        }
        if (item.Referrer is { } page)
        {
            arguments.AddRange(["--add-headers", "Referer:" + page]);
        }
        arguments.AddRange(["--", item.ResolvedUrl ?? item.Url]);

        // Video and sound arrive one after the other; the item shows them as one.
        var streams = new Dictionary<string, (long Downloaded, long Total)>();
        var errors = new List<string>();
        string? finished = null;
        var exit = await _process.RunAsync(exe, arguments, (line, isError) =>
        {
            if (YtDlp.ReadProgress(line) is { } progress)
            {
                lock (streams)
                {
                    streams[progress.Format] = (progress.Downloaded, progress.Total);
                    Report(item, streams, progress.Speed);
                }
            }
            else if (YtDlp.ReadFile(line) is { } file)
            {
                finished = file;
            }
            else if (isError)
            {
                lock (errors)
                {
                    errors.Add(line);
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        item.BytesPerSecond = 0;
        if (exit != 0 || finished is null || !File.Exists(finished))
        {
            var (message, permanent) = YtDlp.Explain(errors, ffmpeg is not null || current.VideoQuality == VideoQuality.AudioOnly);
            throw permanent ? new PermanentDownloadException(message) : new IOException(message);
        }

        // yt-dlp may have chosen another extension (a site with no MP4): the item follows the real file.
        if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(finished)), Path.GetFullPath(item.Directory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            item.FileName = Path.GetFileName(finished);
        }
        InternetMark.Set(finished, item.Url);
        var size = new FileInfo(finished).Length;
        item.TotalBytes = size;
        SetProgress(item, size, size);
        DeletePartial(item);
    }

    public void DeletePartial(DownloadItem item)
    {
        try
        {
            Directory.Delete(PartsFor(item), recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void Report(DownloadItem item, Dictionary<string, (long Downloaded, long Total)> streams, double speed)
    {
        long downloaded = 0, total = 0;
        var known = true;
        foreach (var (done, size) in streams.Values)
        {
            downloaded += done;
            if (size > 0)
            {
                total += size;
            }
            else
            {
                known = false;
            }
        }

        // Until the second stream starts, the item's own estimate (from the site) covers both.
        if (known && total < item.TotalBytes && streams.Count == 1)
        {
            total = item.TotalBytes;
        }
        item.TotalBytes = known && total > 0 ? Math.Max(total, downloaded) : item.TotalBytes;
        item.BytesPerSecond = speed;
        item.Status = DownloadStatus.Downloading;
        SetProgress(item, downloaded, item.TotalBytes);
    }

    /// <summary>The item's progress as one segment, as Haul's own downloader keeps it.</summary>
    private static void SetProgress(DownloadItem item, long downloaded, long total)
    {
        lock (item.SegmentsGate)
        {
            if (item.Segments.Count != 1)
            {
                item.Segments.Clear();
                item.Segments.Add(new DownloadSegment());
            }
            item.Segments[0].End = total > 0 ? total - 1 : -1;
            item.Segments[0].Downloaded = downloaded;
        }
    }
}
