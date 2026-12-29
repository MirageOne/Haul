using System.Text;
using System.Text.Json;
using Haul.Core.Plugins;
using Haul.Core.Settings;

namespace Haul.Core.Video;

/// <summary>
/// Video sites through yt-dlp: a video becomes one download, a playlist or channel its videos. The downloads
/// themselves run through yt-dlp too (see <see cref="YtDlpRunner"/>), in the quality chosen in Settings.
/// </summary>
public sealed class VideoPlugin(VideoTools tools, Func<VideoQuality> quality, IToolProcess? process = null) : ILinkPlugin
{
    /// <summary>The sites whose links go to yt-dlp (and their subdomains).</summary>
    public static readonly IReadOnlySet<string> Sites = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "youtube.com", "youtu.be", "youtube-nocookie.com", "vimeo.com", "dailymotion.com", "dai.ly", "twitch.tv",
        "soundcloud.com", "bandcamp.com", "tiktok.com", "instagram.com", "x.com", "twitter.com", "reddit.com",
        "v.redd.it", "facebook.com", "fb.watch", "bilibili.com", "b23.tv", "rumble.com", "odysee.com",
        "streamable.com", "nicovideo.jp", "ted.com", "kick.com", "bsky.app", "threads.net", "mixcloud.com",
        "peertube.tv", "vk.com", "ok.ru", "9gag.com", "imgur.com",
    };

    private const int MaxNested = 5;
    private readonly IToolProcess _process = process ?? new ToolProcess();

    public string Id => "video";

    public string Name => "Video sites (yt-dlp)";

    public string Description =>
        "YouTube, Vimeo, Twitch, SoundCloud, TikTok and other video sites through yt-dlp: a video becomes a download, a playlist or channel its videos. Links to HLS and DASH streams (.m3u8, .mpd) on any site too. Set up yt-dlp and the quality in Settings.";

    public IReadOnlyList<string> Examples =>
    [
        "https://www.youtube.com/watch?v=VIDEO",
        "https://www.youtube.com/playlist?list=PLAYLIST",
        "https://vimeo.com/123456789",
        "https://example.com/video/master.m3u8",
    ];

    public bool CanHandle(Uri uri) => IsVideoSite(uri) || StreamsPlugin.IsStream(uri);

    public static bool IsVideoSite(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp || uri.AbsolutePath.Length <= 1 && uri.Query.Length == 0)
        {
            return false;
        }
        // The host or any parent domain of it ("m.youtube.com" → "youtube.com"), down to two labels.
        var host = uri.Host.ToLowerInvariant();
        while (true)
        {
            if (Sites.Contains(host))
            {
                return true;
            }
            var dot = host.IndexOf('.');
            if (dot < 0 || host.IndexOf('.', dot + 1) < 0)
            {
                return false;
            }
            host = host[(dot + 1)..];
        }
    }

    public async Task<IReadOnlyList<ResolvedLink>> ResolveAsync(Uri uri, PluginContext context, CancellationToken cancellationToken)
    {
        var exe = tools.YtDlp ?? throw new PluginException("Video sites need yt-dlp. Get it in Settings > Video sites.");
        var chosen = quality();
        var (json, _) = await InfoAsync(exe, uri, chosen, cancellationToken).ConfigureAwait(false);
        var links = YtDlp.ReadInfo(json, chosen, out var nested).ToList();

        // A channel lists its tabs (Videos, Shorts, Live) as playlists: their videos go in the channel's package.
        if (nested.Count > 0)
        {
            using var doc = JsonDocument.Parse(json);
            var package = doc.RootElement.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            foreach (var tab in nested.Take(MaxNested))
            {
                try
                {
                    var (tabJson, _) = await InfoAsync(exe, tab, chosen, cancellationToken).ConfigureAwait(false);
                    links.AddRange(YtDlp.ReadInfo(tabJson, chosen, out _, package));
                }
                catch (PluginException) when (links.Count > 0)
                {
                    // A tab that can't be read (e.g. no live videos) doesn't spoil the rest.
                }
            }
        }

        return links.Count > 0 ? links.DistinctBy(l => l.Url.AbsoluteUri).ToList() : throw new PluginException("yt-dlp found no videos behind this link.");
    }

    private async Task<(string Json, int Exit)> InfoAsync(string exe, Uri uri, VideoQuality chosen, CancellationToken cancellationToken)
    {
        var arguments = new List<string>(YtDlp.CommonArguments) { "-J", "--flat-playlist" };
        arguments.AddRange(YtDlp.FormatArguments(chosen, tools.Ffmpeg is not null));
        arguments.AddRange(["--", uri.AbsoluteUri]);

        var output = new StringBuilder();
        var errors = new List<string>();
        var exit = await _process.RunAsync(exe, arguments, (line, isError) =>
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

        var json = output.ToString().Trim();
        if (exit != 0 || !json.StartsWith('{'))
        {
            throw new PluginException(YtDlp.Explain(errors, tools.Ffmpeg is not null || chosen == VideoQuality.AudioOnly).Message);
        }
        return (json, exit);
    }
}
