using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Haul.Core.Video;

/// <summary>
/// The helper programs video downloads use: yt-dlp, which understands the video sites, and FFmpeg, which it uses
/// to join a video with its sound (sites send the best qualities as separate streams). Haul keeps its own copies
/// in its data folder, downloaded from the projects' GitHub releases and checked against the checksums they
/// publish; a yt-dlp or FFmpeg on the PATH is used when Haul has none. yt-dlp needs updating often, because the
/// sites keep changing; Haul does that by itself for its own copy.
/// </summary>
public sealed class VideoTools(HttpClient http, string directory)
{
    public const string YtDlpRepository = "yt-dlp/yt-dlp";
    public const string FfmpegRepository = "yt-dlp/FFmpeg-Builds";
    public const string FfmpegAsset = "ffmpeg-master-latest-win64-gpl.zip";

    private static readonly TimeSpan UpdateInterval = TimeSpan.FromDays(1);
    private readonly SemaphoreSlim _installGate = new(1, 1);

    public Uri ApiBase { get; init; } = new("https://api.github.com/");

    /// <summary>Where Haul keeps its copies.</summary>
    public string Directory { get; } = directory;

    public string OwnYtDlp => Path.Combine(Directory, "yt-dlp.exe");

    public string OwnFfmpeg => Path.Combine(Directory, "ffmpeg.exe");

    /// <summary>Looks programs up on the PATH; replaceable for tests.</summary>
    public Func<string, string?> FindOnPath { get; init; } = SearchPath;

    /// <summary>yt-dlp to run: Haul's own copy, or one on the PATH, or null.</summary>
    public string? YtDlp => File.Exists(OwnYtDlp) ? OwnYtDlp : FindOnPath("yt-dlp.exe");

    /// <summary>FFmpeg for yt-dlp: Haul's own copy, or one on the PATH, or null.</summary>
    public string? Ffmpeg => File.Exists(OwnFfmpeg) ? OwnFfmpeg : FindOnPath("ffmpeg.exe");

    /// <summary>The version of Haul's own yt-dlp (its release tag), or null.</summary>
    public string? YtDlpVersion => File.Exists(OwnYtDlp) ? ReadState()?.YtDlpVersion : null;

    /// <summary>Raised after a program was installed or updated.</summary>
    public event EventHandler? Changed;

    /// <summary>Downloads the latest yt-dlp (again, when <paramref name="onlyIfNewer"/> is false). Returns its version.</summary>
    public async Task<string> InstallYtDlpAsync(IProgress<double>? progress, CancellationToken cancellationToken, bool onlyIfNewer = false)
    {
        await _installGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var release = await LatestReleaseAsync(YtDlpRepository, cancellationToken).ConfigureAwait(false);
            var state = ReadState() ?? new ToolState();
            if (onlyIfNewer && File.Exists(OwnYtDlp) && state.YtDlpVersion == release.Tag)
            {
                WriteState(state with { YtDlpChecked = DateTimeOffset.UtcNow });
                return release.Tag;
            }

            var sums = await GetStringAsync(release.Asset("SHA2-256SUMS"), cancellationToken).ConfigureAwait(false);
            var expected = ChecksumFor(sums, "yt-dlp.exe") ?? throw new IOException("yt-dlp's release lists no checksum for yt-dlp.exe.");
            var temp = OwnYtDlp + ".download";
            await DownloadAsync(release.Asset("yt-dlp.exe"), temp, expected, progress, cancellationToken).ConfigureAwait(false);
            File.Move(temp, OwnYtDlp, overwrite: true);
            WriteState(state with { YtDlpVersion = release.Tag, YtDlpChecked = DateTimeOffset.UtcNow });
            Changed?.Invoke(this, EventArgs.Empty);
            return release.Tag;
        }
        finally
        {
            _installGate.Release();
        }
    }

    /// <summary>Updates Haul's own yt-dlp when it hasn't been checked for a day. Quietly does nothing on failure.</summary>
    public async Task UpdateIfDueAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(OwnYtDlp) || ReadState() is { } state && DateTimeOffset.UtcNow - state.YtDlpChecked < UpdateInterval)
        {
            return;
        }
        try
        {
            await InstallYtDlpAsync(null, cancellationToken, onlyIfNewer: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or UnauthorizedAccessException)
        {
            // Offline or rate-limited: try again next time.
        }
    }

    /// <summary>Downloads FFmpeg (ffmpeg.exe and ffprobe.exe from yt-dlp's Windows build).</summary>
    public async Task InstallFfmpegAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await _installGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var zip = Path.Combine(Directory, FfmpegAsset + ".download");
        try
        {
            var release = await LatestReleaseAsync(FfmpegRepository, cancellationToken).ConfigureAwait(false);
            var sums = await GetStringAsync(release.Asset("checksums.sha256"), cancellationToken).ConfigureAwait(false);
            var expected = ChecksumFor(sums, FfmpegAsset) ?? throw new IOException($"FFmpeg's release lists no checksum for {FfmpegAsset}.");
            await DownloadAsync(release.Asset(FfmpegAsset), zip, expected, progress, cancellationToken).ConfigureAwait(false);

            using (var archive = ZipFile.OpenRead(zip))
            {
                foreach (var name in new[] { "ffmpeg.exe", "ffprobe.exe" })
                {
                    var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("/bin/" + name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new IOException($"The FFmpeg download has no {name}.");
                    var target = Path.Combine(Directory, name);
                    entry.ExtractToFile(target + ".download", overwrite: true);
                    File.Move(target + ".download", target, overwrite: true);
                }
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            TryDelete(zip);
            _installGate.Release();
        }
    }

    /// <summary>The SHA-256 a checksum list ("hash  name" lines) gives for <paramref name="fileName"/>.</summary>
    public static string? ChecksumFor(string sums, string fileName) =>
        sums.Split('\n')
            .Select(line => line.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length == 2 && parts[1].TrimStart('*') == fileName && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
            .Select(parts => parts[0].ToLowerInvariant())
            .FirstOrDefault();

    private sealed record Release(string Tag, Dictionary<string, Uri> Assets)
    {
        public Uri Asset(string name) => Assets.TryGetValue(name, out var uri) ? uri : throw new IOException($"The release has no {name}.");
    }

    private async Task<Release> LatestReleaseAsync(string repository, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, $"repos/{repository}/releases/latest"));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var root = json.RootElement;
        var assets = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() is { } name
                && Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps)
            {
                assets[name] = uri;
            }
        }
        return new Release(root.GetProperty("tag_name").GetString() ?? "", assets);
    }

    private async Task<string> GetStringAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Downloads to <paramref name="path"/> and checks it; a file that doesn't match is deleted.</summary>
    private async Task DownloadAsync(Uri uri, string path, string sha256, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        System.IO.Directory.CreateDirectory(Directory);
        try
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    done += read;
                    if (total > 0)
                    {
                        progress?.Report((double)done / total);
                    }
                }
            }

            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != sha256)
            {
                throw new IOException($"{Path.GetFileName(uri.AbsolutePath)} doesn't match its published checksum, so it wasn't used.");
            }
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    private sealed record ToolState
    {
        public string? YtDlpVersion { get; init; }

        public DateTimeOffset YtDlpChecked { get; init; }
    }

    private string StatePath => Path.Combine(Directory, "tools.json");

    private ToolState? ReadState()
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(StatePath));
            var root = json.RootElement;
            return new ToolState
            {
                YtDlpVersion = root.TryGetProperty("ytDlpVersion", out var v) ? v.GetString() : null,
                YtDlpChecked = root.TryGetProperty("ytDlpChecked", out var c) && c.TryGetDateTimeOffset(out var at) ? at : default,
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void WriteState(ToolState state)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var json = new System.Text.Json.Nodes.JsonObject
        {
            ["ytDlpVersion"] = state.YtDlpVersion,
            ["ytDlpChecked"] = state.YtDlpChecked,
        };
        Settings.AtomicFile.WriteAllText(StatePath, json.ToJsonString());
    }

    private static string? SearchPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(dir =>
            {
                try
                {
                    return Path.Combine(dir.Trim('"'), fileName);
                }
                catch (ArgumentException)
                {
                    return null;
                }
            })
            .FirstOrDefault(File.Exists);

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
}
