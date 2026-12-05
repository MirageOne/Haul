using Haul.Core.Downloads;
using Haul.Core.Settings;
using Haul.Core.Video;

namespace Haul.Core.Tests;

public sealed class ConvertTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static MediaInfo Media(string? video = "h264", string? audio = "aac", string format = "mov,mp4,m4a,3gp,3g2,mj2", string? pixels = "yuv420p", int height = 1080) =>
        new(video, pixels, height, audio, TimeSpan.FromSeconds(10), format);

    // ---- What FFmpeg is asked to do ----

    [Fact]
    public void An_H264_AAC_MP4_needs_no_converting()
    {
        Assert.Null(Converter.Plan(Media(), ConvertKind.Mp4, "clip.mp4"));
    }

    [Fact]
    public void Fitting_streams_in_another_container_are_copied_not_re_encoded()
    {
        var plan = Converter.Plan(Media(format: "matroska,webm"), ConvertKind.Mp4, "clip.mkv")!;
        Assert.Equal("copy", plan[plan.IndexOf("-c:v") + 1]);
        Assert.Equal("copy", plan[plan.IndexOf("-c:a") + 1]);
        Assert.Equal("mp4", plan[plan.IndexOf("-f") + 1]);
        Assert.Contains("+faststart", plan);
    }

    [Fact]
    public void VP9_with_Opus_is_re_encoded_to_H264_and_AAC()
    {
        var plan = Converter.Plan(Media("vp9", "opus", "matroska,webm"), ConvertKind.Mp4, "clip.webm")!;
        Assert.Equal("libx264", plan[plan.IndexOf("-c:v") + 1]);
        Assert.Equal("yuv420p", plan[plan.IndexOf("-pix_fmt") + 1]);
        Assert.Equal("aac", plan[plan.IndexOf("-c:a") + 1]);
    }

    [Fact]
    public void Ten_bit_H264_is_re_encoded_because_many_players_cant_show_it()
    {
        var plan = Converter.Plan(Media(pixels: "yuv420p10le"), ConvertKind.Mp4, "clip.mp4")!;
        Assert.Equal("libx264", plan[plan.IndexOf("-c:v") + 1]);
        Assert.Equal("copy", plan[plan.IndexOf("-c:a") + 1]);
    }

    [Fact]
    public void Smaller_scales_down_to_720p_but_never_up()
    {
        var plan = Converter.Plan(Media(), ConvertKind.Smaller, "clip.mp4")!;
        Assert.Equal("scale=-2:'trunc(min(720,ih)/2)*2'", plan[plan.IndexOf("-vf") + 1]);
        Assert.Equal("128k", plan[plan.IndexOf("-b:a") + 1]);
    }

    [Fact]
    public void Sound_only_drops_the_video_and_copies_sound_that_already_fits()
    {
        var mp3 = Converter.Plan(Media(audio: "opus"), ConvertKind.Mp3, "clip.webm")!;
        Assert.Contains("-vn", mp3);
        Assert.Equal("libmp3lame", mp3[mp3.IndexOf("-c:a") + 1]);

        var m4a = Converter.Plan(Media(), ConvertKind.M4a, "clip.mp4")!;
        Assert.Equal("copy", m4a[m4a.IndexOf("-c:a") + 1]);
        Assert.Null(Converter.Plan(Media(video: null), ConvertKind.M4a, "song.m4a"));
    }

    [Fact]
    public void A_file_without_the_stream_asked_for_says_so()
    {
        Assert.Throws<ConvertException>(() => Converter.Plan(Media(video: null), ConvertKind.Mp4, "song.m4a"));
        Assert.Throws<ConvertException>(() => Converter.Plan(Media(audio: null), ConvertKind.Mp3, "silent.mp4"));
    }

    [Theory]
    [InlineData("Clip.webm", ConvertKind.Mp4, "Clip.mp4")]
    [InlineData("Clip.mp4", ConvertKind.Mp4, "Clip (H.264).mp4")]
    [InlineData("Clip.mp4", ConvertKind.Smaller, "Clip (720p).mp4")]
    [InlineData("Clip.mkv", ConvertKind.Mp3, "Clip.mp3")]
    [InlineData("Song.m4a", ConvertKind.M4a, "Song (converted).m4a")]
    public void The_converted_file_is_named_after_the_original(string input, ConvertKind kind, string expected)
    {
        Assert.Equal(expected, Converter.OutputName(input, kind));
    }

    [Fact]
    public void Videos_can_become_anything_and_songs_only_songs()
    {
        Assert.Equal(4, Converter.KindsFor("a.webm").Count);
        Assert.Equal([ConvertKind.Mp3, ConvertKind.M4a], Converter.KindsFor("a.flac"));
        Assert.Empty(Converter.KindsFor("a.zip"));
    }

    [Fact]
    public void Ffprobe_output_gives_the_codecs_and_skips_cover_art()
    {
        var info = Converter.ReadProbe("""
            {"streams":[
              {"codec_type":"video","codec_name":"mjpeg","disposition":{"attached_pic":1}},
              {"codec_type":"audio","codec_name":"opus"},
              {"codec_type":"video","codec_name":"vp9","pix_fmt":"yuv420p","height":2160,"disposition":{"attached_pic":0}}],
             "format":{"format_name":"matroska,webm","duration":"212.5"}}
            """);
        Assert.Equal("vp9", info.VideoCodec);
        Assert.Equal(2160, info.Height);
        Assert.Equal("opus", info.AudioCodec);
        Assert.Equal(TimeSpan.FromSeconds(212.5), info.Duration);
    }

    [Fact]
    public void Progress_lines_give_microseconds_done()
    {
        Assert.Equal(1_500_000, Converter.ReadProgress("out_time_us=1500000"));
        Assert.Null(Converter.ReadProgress("out_time_us=N/A"));
        Assert.Null(Converter.ReadProgress("progress=continue"));
    }

    // ---- Converting finished downloads ----

    [Fact]
    public async Task A_finished_video_converts_beside_the_original_with_progress()
    {
        var ffmpeg = new FakeFfmpeg { Probe = Probe("vp9", "opus") };
        var settings = new HaulSettings { DownloadDirectory = _dir.Path };
        await using var manager = Manager(settings, ffmpeg, "webm");
        var item = await DownloadAsync(manager);

        var seen = new List<double>();
        ffmpeg.OnProgress = () => seen.Add(item.ConvertProgress);
        manager.Convert(item, ConvertKind.Mp4);
        await Until(() => item.Conversion is ConvertState.Converted or ConvertState.Failed, "the conversion");

        Assert.Equal(ConvertState.Converted, item.Conversion);
        Assert.Equal("Clip.webm", item.FileName); // the original is kept
        Assert.True(File.Exists(item.FullPath));
        Assert.Equal(Path.Combine(_dir.Path, "Clip.mp4"), item.ConvertedTo);
        Assert.True(File.Exists(item.ConvertedTo));
        Assert.Contains(seen, p => p is > 0.2 and < 1);
        Assert.Empty(Directory.GetFiles(_dir.Path, "*.haulconvert"));
        Assert.True(manager.IsSettled(item));

        var args = ffmpeg.Calls.Single(c => c.Exe.EndsWith("ffmpeg.exe", StringComparison.Ordinal)).Args;
        Assert.Equal(item.FullPath, args[args.IndexOf("-i") + 1]);
        Assert.Equal("libx264", args[args.IndexOf("-c:v") + 1]);
    }

    [Fact]
    public async Task A_video_that_already_plays_everywhere_is_left_alone()
    {
        var ffmpeg = new FakeFfmpeg { Probe = Probe("h264", "aac", "mov,mp4,m4a,3gp,3g2,mj2") };
        var settings = new HaulSettings { DownloadDirectory = _dir.Path };
        await using var manager = Manager(settings, ffmpeg, "mp4");
        var item = await DownloadAsync(manager);

        manager.Convert(item, ConvertKind.Mp4);
        await Until(() => item.Conversion is ConvertState.Converted or ConvertState.Failed, "the check");
        Assert.Equal(ConvertState.Converted, item.Conversion);
        Assert.Contains("nothing to convert", item.ConvertMessage);
        Assert.DoesNotContain(ffmpeg.Calls, c => c.Exe.EndsWith("ffmpeg.exe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_the_setting_on_a_video_download_becomes_an_MP4_in_place()
    {
        var ffmpeg = new FakeFfmpeg { Probe = Probe("av1", "opus") };
        var settings = new HaulSettings { DownloadDirectory = _dir.Path, ConvertVideosToMp4 = true };
        await using var manager = Manager(settings, ffmpeg, "webm");
        var item = await DownloadAsync(manager, settle: false);

        await Until(() => item.Conversion is ConvertState.Converted or ConvertState.Failed, "the conversion");
        Assert.Equal(ConvertState.Converted, item.Conversion);
        Assert.Equal("Clip.mp4", item.FileName);
        Assert.True(File.Exists(item.FullPath));
        Assert.False(File.Exists(Path.Combine(_dir.Path, "Clip.webm")));
        Assert.Equal(new FileInfo(item.FullPath).Length, item.TotalBytes);
    }

    [Fact]
    public async Task A_failed_conversion_says_why_and_keeps_the_original()
    {
        var ffmpeg = new FakeFfmpeg { Probe = Probe("vp9", "opus"), Fail = true };
        var settings = new HaulSettings { DownloadDirectory = _dir.Path };
        await using var manager = Manager(settings, ffmpeg, "webm");
        var item = await DownloadAsync(manager);

        manager.Convert(item, ConvertKind.Smaller);
        await Until(() => item.Conversion is ConvertState.Converted or ConvertState.Failed, "the failure");
        Assert.Equal(ConvertState.Failed, item.Conversion);
        Assert.Equal("FFmpeg couldn't convert it: Invalid data found when processing input", item.ConvertMessage);
        Assert.True(File.Exists(item.FullPath));
        Assert.Empty(Directory.GetFiles(_dir.Path, "*.haulconvert"));
    }

    [Fact]
    public async Task Stopping_a_conversion_cleans_up_and_keeps_the_original()
    {
        var ffmpeg = new FakeFfmpeg { Probe = Probe("vp9", "opus"), Block = true };
        var settings = new HaulSettings { DownloadDirectory = _dir.Path };
        await using var manager = Manager(settings, ffmpeg, "webm");
        var item = await DownloadAsync(manager);

        manager.Convert(item, ConvertKind.Mp4);
        await Until(() => item.ConvertProgress > 0, "the conversion to start");
        Assert.True(manager.IsBusy);
        manager.StopConverting(item);
        await Until(() => item.Conversion == ConvertState.None, "the stop");
        await Until(() => !manager.IsBusy, "the manager to be idle");
        Assert.True(File.Exists(item.FullPath));
        Assert.Empty(Directory.GetFiles(_dir.Path, "*.haulconvert"));
        Assert.False(File.Exists(Path.Combine(_dir.Path, "Clip.mp4")));
    }

    [Fact]
    public async Task Without_FFmpeg_converting_is_not_offered()
    {
        var settings = new HaulSettings { DownloadDirectory = _dir.Path };
        var tools = new VideoTools(new HttpClient(new FakeSite()), Path.Combine(_dir.Path, "none")) { FindOnPath = _ => null };
        await using var manager = new DownloadManager(new HttpClient(new FakeSite()), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings)
        {
            Converter = new Converter(tools),
        };
        var file = Path.Combine(_dir.Path, "a.webm");
        await File.WriteAllBytesAsync(file, new byte[10]);
        Assert.False(manager.CanConvert(new DownloadItem { Url = "https://example.com/a.webm", FileName = "a.webm", Directory = _dir.Path, Status = DownloadStatus.Completed }));
    }

    // ---- Helpers ----

    private DownloadManager Manager(HaulSettings settings, FakeFfmpeg ffmpeg, string extension)
    {
        // Converter wants ffmpeg.exe with ffprobe.exe beside it; the fake process stands in for both.
        var bin = Path.Combine(_dir.Path, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "ffmpeg.exe"), "");
        File.WriteAllText(Path.Combine(bin, "ffprobe.exe"), "");
        var tools = new VideoTools(new HttpClient(new FakeSite()), Path.Combine(_dir.Path, "tools"))
        {
            FindOnPath = name => name == "yt-dlp.exe" ? @"C:\fake\yt-dlp.exe" : name == "ffmpeg.exe" ? Path.Combine(bin, "ffmpeg.exe") : null,
        };
        return new DownloadManager(new HttpClient(new FakeSite()), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings)
        {
            Runners = [new YtDlpRunner(tools, () => settings, Path.Combine(_dir.Path, "parts"), new FakeYtDlp(extension))],
            Converter = new Converter(tools, ffmpeg),
        };
    }

    private static async Task<DownloadItem> DownloadAsync(DownloadManager manager, bool settle = true)
    {
        var item = manager.Add([new DownloadRequest("https://www.youtube.com/watch?v=abc") { FileName = "Clip.mp4", Handler = YtDlp.Handler }])[0];
        await Until(() => item.Status is DownloadStatus.Completed or DownloadStatus.Failed, "the download");
        Assert.Equal(DownloadStatus.Completed, item.Status);
        if (settle)
        {
            await Until(() => manager.IsSettled(item), "the download to settle");
        }
        return item;
    }

    private static string Probe(string video, string audio, string format = "matroska,webm") =>
        $$$"""{"streams":[{"codec_type":"video","codec_name":"{{{video}}}","pix_fmt":"yuv420p","height":1080},{"codec_type":"audio","codec_name":"{{{audio}}}"}],"format":{"format_name":"{{{format}}}","duration":"10.0"}}""";

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(50);
        }
        Assert.True(condition(), $"Timed out waiting for {what}.");
    }

    /// <summary>Writes the video yt-dlp would have downloaded.</summary>
    private sealed class FakeYtDlp(string extension) : IToolProcess
    {
        public async Task<int> RunAsync(string exe, IReadOnlyList<string> arguments, Action<string, bool> onLine, CancellationToken cancellationToken)
        {
            var args = arguments.ToList();
            var home = args[args.IndexOf("-P") + 1]["home:".Length..];
            var file = Path.Combine(home, args[args.IndexOf("-o") + 1].Replace("%(ext)s", extension, StringComparison.Ordinal));
            await File.WriteAllBytesAsync(file, new byte[1000], cancellationToken);
            onLine("HAULFILE\t" + file, false);
            return 0;
        }
    }

    /// <summary>Answers like ffprobe (with <see cref="Probe"/>) and ffmpeg (progress over 10 s, then the output file).</summary>
    private sealed class FakeFfmpeg : IToolProcess
    {
        public string Probe { get; init; } = "{}";

        public bool Fail { get; init; }

        /// <summary>Keeps "converting" until cancelled.</summary>
        public bool Block { get; init; }

        public Action? OnProgress { get; set; }

        public List<(string Exe, List<string> Args)> Calls { get; } = [];

        public async Task<int> RunAsync(string exe, IReadOnlyList<string> arguments, Action<string, bool> onLine, CancellationToken cancellationToken)
        {
            var args = arguments.ToList();
            lock (Calls)
            {
                Calls.Add((exe, args));
            }
            if (exe.EndsWith("ffprobe.exe", StringComparison.Ordinal))
            {
                onLine(Probe, false);
                return 0;
            }

            var output = args[^1];
            await File.WriteAllTextAsync(output, "partial", cancellationToken);
            foreach (var seconds in new[] { 0, 3, 6 })
            {
                onLine("out_time_us=" + seconds * 1_000_000, false);
                onLine("progress=continue", false);
                OnProgress?.Invoke();
            }
            if (Block)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            if (Fail)
            {
                onLine("Invalid data found when processing input", true);
                return 1;
            }
            await File.WriteAllBytesAsync(output, new byte[600], cancellationToken);
            onLine("progress=end", false);
            return 0;
        }
    }
}
