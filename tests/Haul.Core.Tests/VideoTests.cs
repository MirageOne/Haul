using System.Net;
using System.Security.Cryptography;
using Haul.Core.Downloads;
using Haul.Core.Plugins;
using Haul.Core.Settings;
using Haul.Core.Video;

namespace Haul.Core.Tests;

public sealed class VideoTests : IDisposable
{
    private const string FakeExe = @"C:\fake\yt-dlp.exe";

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private VideoTools Tools(bool ffmpeg = false, HttpClient? http = null) =>
        new(http ?? new HttpClient(new FakeSite()), Path.Combine(_dir.Path, "tools"))
        {
            FindOnPath = name => name == "yt-dlp.exe" ? FakeExe : name == "ffmpeg.exe" && ffmpeg ? @"C:\fake\ffmpeg.exe" : null,
        };

    // ---- What gets sent to yt-dlp ----

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc", true)]
    [InlineData("https://m.youtube.com/watch?v=abc", true)]
    [InlineData("https://youtu.be/abc", true)]
    [InlineData("https://music.youtube.com/watch?v=abc", true)]
    [InlineData("https://vimeo.com/123", true)]
    [InlineData("https://artist.bandcamp.com/album/x", true)]
    [InlineData("https://www.youtube.com/", false)]
    [InlineData("https://notyoutube.com/watch?v=abc", false)]
    [InlineData("https://youtube.com.example.org/watch", false)]
    [InlineData("https://example.com/video.mp4", false)]
    public void Video_sites_are_recognised(string url, bool video) => Assert.Equal(video, VideoPlugin.IsVideoSite(new Uri(url)));

    [Fact]
    public void Quality_picks_formats_that_fit_without_FFmpeg_too()
    {
        Assert.Equal(["-f", "bv*+ba/b", "-S", "res:1080,vcodec:h264,ext:mp4:m4a", "--merge-output-format", "mp4"], YtDlp.FormatArguments(VideoQuality.P1080, hasFfmpeg: true));
        Assert.Equal(["-f", "b", "-S", "res,vcodec:h264,ext:mp4:m4a"], YtDlp.FormatArguments(VideoQuality.Best, hasFfmpeg: false));
        Assert.Equal("ba[ext=m4a]/ba/b", YtDlp.FormatArguments(VideoQuality.AudioOnly, hasFfmpeg: false)[1]);
        Assert.Equal(".m4a", YtDlp.ExtensionFor(VideoQuality.AudioOnly));
    }

    // ---- What yt-dlp says ----

    [Fact]
    public void A_video_becomes_one_link_with_the_chosen_formats_size()
    {
        var links = YtDlp.ReadInfo("""
            {"id":"abc","title":"My: \"Video\" / Part 1?","uploader":"Some Channel","webpage_url":"https://www.youtube.com/watch?v=abc",
             "requested_formats":[{"format_id":"137","filesize":1000},{"format_id":"140","filesize_approx":200.7}]}
            """, VideoQuality.P1080, out var nested);
        var link = Assert.Single(links);
        Assert.Empty(nested);
        Assert.Equal(("https://www.youtube.com/watch?v=abc", 1200L, "Some Channel", YtDlp.Handler), (link.Url.AbsoluteUri, link.Size, link.Package, link.Handler));
        Assert.EndsWith(".mp4", link.FileName);
        Assert.DoesNotContain(link.FileName!, c => Path.GetInvalidFileNameChars().Contains(c));
    }

    [Fact]
    public void A_playlist_becomes_its_videos_and_a_channel_its_tabs()
    {
        var playlist = YtDlp.ReadInfo("""
            {"_type":"playlist","title":"Mix","entries":[
              {"_type":"url","ie_key":"Youtube","id":"a1","title":"First","url":"https://www.youtube.com/watch?v=a1"},
              {"_type":"url","ie_key":"Youtube","id":"a2","url":"https://www.youtube.com/watch?v=a2"},
              {"_type":"url","id":"x","url":"not a link"}]}
            """, VideoQuality.AudioOnly, out var none);
        Assert.Empty(none);
        Assert.Equal(["First.m4a", "a2.m4a"], playlist.Select(l => l.FileName));
        Assert.All(playlist, l => Assert.Equal(("Mix", -1L), (l.Package, l.Size)));

        var channel = YtDlp.ReadInfo("""
            {"_type":"playlist","title":"Some Channel","entries":[
              {"_type":"url","ie_key":"YoutubeTab","url":"https://www.youtube.com/@some/videos","title":"Videos"},
              {"_type":"playlist","url":"https://www.youtube.com/@some/shorts"}]}
            """, VideoQuality.P720, out var tabs);
        Assert.Empty(channel);
        Assert.Equal(["https://www.youtube.com/@some/videos", "https://www.youtube.com/@some/shorts"], tabs.Select(t => t.AbsoluteUri));
    }

    [Theory]
    [InlineData("ERROR: [youtube] abc: Video unavailable. This video has been removed by the uploader", "Video unavailable. This video has been removed by the uploader", true)]
    [InlineData("ERROR: [youtube] abc: Sign in to confirm you’re not a bot. Use --cookies-from-browser", "The site wants a sign-in", true)]
    [InlineData("ERROR: Unsupported URL: https://example.com/", "yt-dlp doesn't know this site", true)]
    [InlineData("ERROR: [download] Got error: The read operation timed out", "Got error: The read operation timed out", false)]
    public void Errors_become_plain_messages(string line, string start, bool permanent)
    {
        var (message, isPermanent) = YtDlp.Explain(["WARNING: something", line]);
        Assert.StartsWith(start, message);
        Assert.Equal(permanent, isPermanent);
    }

    [Fact]
    public void A_video_that_needs_FFmpeg_says_so_when_it_is_missing()
    {
        string[] lines = ["ERROR: [youtube] jNQXAC9IVRw: Requested format is not available. Use --list-formats for a list of available formats"];
        Assert.Contains("Get FFmpeg", YtDlp.Explain(lines, hasFfmpeg: false).Message);
        Assert.StartsWith("Requested format is not available", YtDlp.Explain(lines, hasFfmpeg: true).Message);
    }

    [Fact]
    public void Progress_and_file_lines_are_read()
    {
        Assert.Equal(new YtDlp.Progress("137", 500, 1000, 2048.5), YtDlp.ReadProgress("HAUL\t137\t500\t1000\tNA\t2048.5"));
        Assert.Equal(new YtDlp.Progress("hls-1", 10, 900, 0), YtDlp.ReadProgress("HAUL\thls-1\t10\tNA\t900.4\tNA"));
        Assert.Null(YtDlp.ReadProgress("[download] 50% of 10MiB"));
        Assert.Equal(@"D:\Videos\a b.mp4", YtDlp.ReadFile("HAULFILE\tD:\\Videos\\a b.mp4"));
    }

    // ---- The plugin ----

    [Fact]
    public async Task Without_yt_dlp_a_video_link_says_where_to_get_it()
    {
        var tools = new VideoTools(new HttpClient(new FakeSite()), _dir.Path) { FindOnPath = _ => null };
        var ex = await Assert.ThrowsAsync<PluginException>(() =>
            new VideoPlugin(tools, () => VideoQuality.Best).ResolveAsync(new Uri("https://youtu.be/abc"), new PluginContext(new HttpClient()), CancellationToken.None));
        Assert.Contains("Settings > Video sites", ex.Message);
    }

    [Fact]
    public async Task A_channel_link_asks_about_each_tab_and_collects_the_videos()
    {
        var yt = new FakeYtDlp();
        yt.Info["https://www.youtube.com/@some"] = """
            {"_type":"playlist","title":"Some","entries":[{"_type":"url","ie_key":"YoutubeTab","url":"https://www.youtube.com/@some/videos"},
                                                           {"_type":"url","ie_key":"YoutubeTab","url":"https://www.youtube.com/@some/streams"}]}
            """;
        yt.Info["https://www.youtube.com/@some/videos"] = """
            {"_type":"playlist","title":"Some - Videos","entries":[{"url":"https://www.youtube.com/watch?v=v1","title":"One"}]}
            """;
        var links = await new VideoPlugin(Tools(ffmpeg: true), () => VideoQuality.P1080, yt)
            .ResolveAsync(new Uri("https://www.youtube.com/@some"), new PluginContext(new HttpClient()), CancellationToken.None);

        var video = Assert.Single(links);
        Assert.Equal(("One.mp4", "Some"), (video.FileName, video.Package));
        var first = yt.Calls[0];
        Assert.Equal(FakeExe, first.Exe);
        Assert.Contains("--flat-playlist", first.Args);
        Assert.Contains("--merge-output-format", first.Args);
        Assert.Equal(["--", "https://www.youtube.com/@some"], first.Args[^2..]);
        Assert.Equal(3, yt.Calls.Count); // the streams tab failed quietly
    }

    [Fact]
    public async Task A_video_yt_dlp_refuses_gets_its_reason()
    {
        var yt = new FakeYtDlp();
        var ex = await Assert.ThrowsAsync<PluginException>(() => new VideoPlugin(Tools(), () => VideoQuality.Best, yt)
            .ResolveAsync(new Uri("https://www.youtube.com/watch?v=gone"), new PluginContext(new HttpClient()), CancellationToken.None));
        Assert.Equal("Video unavailable", ex.Message);
    }

    // ---- Downloading ----

    [Fact]
    public async Task A_video_downloads_through_yt_dlp_with_progress_and_its_real_name()
    {
        var yt = new FakeYtDlp { Extension = "webm" };
        var settings = new HaulSettings { DownloadDirectory = _dir.Path, VideoQuality = VideoQuality.P720, SpeedLimitKBps = 500 };
        var parts = Path.Combine(_dir.Path, "parts");
        var runner = new YtDlpRunner(Tools(ffmpeg: true), () => settings, parts, yt);
        await using var manager = new DownloadManager(new HttpClient(new FakeSite()), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings)
        {
            Runners = [runner],
        };

        var seen = new List<double?>();
        yt.OnProgress = () => seen.Add(manager.Items.FirstOrDefault()?.Progress);
        var item = manager.Add([new DownloadRequest("https://www.youtube.com/watch?v=abc") { FileName = "My Video.mp4", Size = 1000, Handler = YtDlp.Handler }])[0];
        await Until(() => item.Status is DownloadStatus.Completed or DownloadStatus.Failed, "the video");

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal("My Video.webm", item.FileName);
        Assert.True(File.Exists(item.FullPath));
        Assert.Equal(1, item.Progress);
        Assert.Contains(seen, p => p is > 0.3 and < 1); // progress showed along the way, both streams as one
        Assert.Equal(seen.Order(), seen); // and never went backwards
        Assert.False(Directory.Exists(runner.PartsFor(item)));

        var args = yt.Calls.Single().Args;
        Assert.Equal("My Video.%(ext)s", args[args.IndexOf("-o") + 1]);
        Assert.Equal("home:" + _dir.Path, args[args.IndexOf("-P") + 1]);
        Assert.Equal("500K", args[args.IndexOf("--limit-rate") + 1]);
        Assert.Equal(@"C:\fake\ffmpeg.exe", args[args.IndexOf("--ffmpeg-location") + 1]);
        Assert.Contains("res:720,vcodec:h264,ext:mp4:m4a", args);
    }

    [Fact]
    public async Task A_removed_video_fails_for_good_and_says_why()
    {
        var yt = new FakeYtDlp();
        var settings = new HaulSettings { DownloadDirectory = _dir.Path, AutoRetries = 3 };
        await using var manager = new DownloadManager(new HttpClient(new FakeSite()), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings)
        {
            Runners = [new YtDlpRunner(Tools(), () => settings, Path.Combine(_dir.Path, "parts"), yt)],
        };

        var item = manager.Add([new DownloadRequest("https://www.youtube.com/watch?v=gone") { FileName = "x.mp4", Handler = YtDlp.Handler }])[0];
        await Until(() => item.Status == DownloadStatus.Failed, "the failure");
        Assert.Equal("Video unavailable", item.Error);
        await Task.Delay(300);
        Assert.Single(yt.Calls); // no retries: trying again can't help
    }

    // ---- Getting yt-dlp ----

    [Fact]
    public async Task yt_dlp_is_installed_only_when_it_matches_its_published_checksum()
    {
        var exe = RandomNumberGenerator.GetBytes(4096);
        var sha = Convert.ToHexStringLower(SHA256.HashData(exe));
        var site = new FakeSite();
        site.Json("https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest", """
            {"tag_name":"2026.11.23","assets":[
              {"name":"yt-dlp.exe","browser_download_url":"https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/yt-dlp.exe"},
              {"name":"SHA2-256SUMS","browser_download_url":"https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/SHA2-256SUMS"}]}
            """);
        site.Add("https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/SHA2-256SUMS", HttpStatusCode.OK, $"{new string('0', 64)}  yt-dlp_linux\n{sha}  yt-dlp.exe\n", "text/plain");
        var download = new BytesSite(exe, site);
        var tools = new VideoTools(new HttpClient(download), Path.Combine(_dir.Path, "tools")) { FindOnPath = _ => null };

        Assert.Equal("2026.11.23", await tools.InstallYtDlpAsync(null, CancellationToken.None));
        Assert.Equal(exe, await File.ReadAllBytesAsync(tools.OwnYtDlp));
        Assert.Equal((tools.OwnYtDlp, "2026.11.23"), (tools.YtDlp, tools.YtDlpVersion));

        // The same version again isn't downloaded again.
        download.Downloads = 0;
        await tools.InstallYtDlpAsync(null, CancellationToken.None, onlyIfNewer: true);
        Assert.Equal(0, download.Downloads);

        // A file that doesn't match is refused, and the working copy stays.
        download.Data = RandomNumberGenerator.GetBytes(4096);
        var ex = await Assert.ThrowsAsync<IOException>(() => tools.InstallYtDlpAsync(null, CancellationToken.None));
        Assert.Contains("checksum", ex.Message);
        Assert.Equal(exe, await File.ReadAllBytesAsync(tools.OwnYtDlp));
        Assert.Empty(Directory.GetFiles(tools.Directory, "*.download"));
    }

    [Fact]
    public void Checksum_lists_are_read()
    {
        var sums = "abc  short\n" + new string('a', 64) + " *yt-dlp.exe\r\n" + new string('b', 64) + "  yt-dlp.exe.zip\n";
        Assert.Equal(new string('a', 64), VideoTools.ChecksumFor(sums, "yt-dlp.exe"));
        Assert.Null(VideoTools.ChecksumFor(sums, "short"));
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(50);
        }
        Assert.True(condition(), $"Timed out waiting for {what}.");
    }

    /// <summary>Answers like yt-dlp: info for set links, a download in two streams, "Video unavailable" for "gone".</summary>
    private sealed class FakeYtDlp : IToolProcess
    {
        public Dictionary<string, string> Info { get; } = [];

        public List<(string Exe, List<string> Args)> Calls { get; } = [];

        public string Extension { get; init; } = "mp4";

        public Action? OnProgress { get; set; }

        public async Task<int> RunAsync(string exe, IReadOnlyList<string> arguments, Action<string, bool> onLine, CancellationToken cancellationToken)
        {
            var args = arguments.ToList();
            lock (Calls)
            {
                Calls.Add((exe, args));
            }
            var url = args[^1];
            if (url.Contains("gone", StringComparison.Ordinal))
            {
                onLine("ERROR: [youtube] gone: Video unavailable", true);
                return 1;
            }

            if (args.Contains("-J"))
            {
                if (!Info.TryGetValue(url, out var json))
                {
                    onLine("ERROR: [youtube:tab] x: This channel does not have a streams tab", true);
                    return 1;
                }
                foreach (var line in json.Split('\n'))
                {
                    onLine(line, false);
                }
                return 0;
            }

            // A download: video then sound, each in steps, then the joined file.
            var home = args[args.IndexOf("-P") + 1]["home:".Length..];
            var temp = args[args.LastIndexOf("-P") + 1]["temp:".Length..];
            Assert.True(Directory.Exists(temp));
            await File.WriteAllTextAsync(Path.Combine(temp, "x.part"), "partial", cancellationToken);
            foreach (var (format, size) in new[] { ("247", 700L), ("251", 300L) })
            {
                for (long done = 0; done <= size; done += size / 2)
                {
                    onLine($"HAUL\t{format}\t{done}\t{size}\tNA\t1000", false);
                    OnProgress?.Invoke();
                }
            }
            var file = Path.Combine(home, args[args.IndexOf("-o") + 1].Replace("%(ext)s", Extension, StringComparison.Ordinal));
            await File.WriteAllBytesAsync(file, new byte[1000], cancellationToken);
            onLine("HAULFILE\t" + file, false);
            return 0;
        }
    }

    /// <summary>Serves <see cref="Data"/> for an exe download, and everything else from a <see cref="FakeSite"/>.</summary>
    private sealed class BytesSite(byte[] data, FakeSite site) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _site = new(site);

        public byte[] Data { get; set; } = data;

        public int Downloads { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/yt-dlp.exe", StringComparison.Ordinal))
            {
                Downloads++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
            }
            return _site.SendAsync(request, cancellationToken);
        }
    }
}
