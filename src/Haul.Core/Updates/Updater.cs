using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Haul.Core.Updates;

public sealed record UpdateAsset(string Name, string ApiUrl, long Size, string? Sha256, string? ChecksumApiUrl);

public sealed record UpdateInfo(Version Version, string Tag, string Title, string Notes, string PageUrl, UpdateAsset Asset);

public enum UpdateCheckStatus
{
    UpToDate,
    Available,

    /// <summary>Nothing to check against: no release published yet, or none built for this PC.</summary>
    NotAvailable,

    Failed,
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateInfo? Update = null, string? Message = null);

/// <summary>
/// Updates Haul from its GitHub releases: finds the latest release, downloads the <c>Haul-&lt;version&gt;-&lt;arch&gt;.exe</c>
/// built for this PC, checks it against the SHA-256 GitHub publishes for it (or a <c>.sha256</c> file next to it),
/// and swaps it in for the running Haul.exe. It reads the public repository's releases through GitHub's API (no
/// sign-in needed; GitHub allows 60 such requests an hour per address, and Haul checks once a day).
/// </summary>
public sealed partial class Updater(HttpClient http, string repository = Updater.Repository, string? architecture = null)
{
    public const string Repository = "MirageOne/Haul";

    private readonly string _architecture = architecture ?? RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "arm64",
        _ => "x64",
    };

    public string ReleasesPage => $"https://github.com/{repository}/releases";

    /// <summary>
    /// How long a download may go without receiving anything before it's given up on. HttpClient's own timeout
    /// stops at the headers, so a connection that dies silently would otherwise leave the download hanging.
    /// </summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public async Task<UpdateCheckResult> CheckAsync(Version current, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        JsonElement release;
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(UpdateCheckStatus.NotAvailable, Message: "No release of Haul is published yet.");
            }
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                return new UpdateCheckResult(UpdateCheckStatus.Failed, Message: "GitHub is limiting requests right now. Haul tries again later.");
            }
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(UpdateCheckStatus.Failed, Message: $"GitHub answered {(int)response.StatusCode}.");
            }
            release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).RootElement;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, Message: ex is JsonException ? "GitHub sent something unexpected." : "Couldn't reach GitHub.");
        }

        var tag = Text(release, "tag_name");
        if (ParseVersion(tag) is not { } version)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, Message: $"The latest release ({tag}) has no version number Haul understands.");
        }
        if (version <= Normalize(current))
        {
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
        }

        var assets = release.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray()] : new List<JsonElement>();
        var exe = assets.FirstOrDefault(a => Regex.IsMatch(Text(a, "name"), $@"^Haul-[\w.\-]*-{_architecture}\.exe$", RegexOptions.IgnoreCase));
        if (exe.ValueKind != JsonValueKind.Object)
        {
            return new UpdateCheckResult(UpdateCheckStatus.NotAvailable, Message: $"Haul {version} is out, but has no {_architecture} build to install.");
        }

        var name = Text(exe, "name");
        var digest = Text(exe, "digest");
        var checksum = assets.FirstOrDefault(a => Text(a, "name").Equals(name + ".sha256", StringComparison.OrdinalIgnoreCase));
        var asset = new UpdateAsset(
            name,
            Text(exe, "url"),
            exe.TryGetProperty("size", out var size) && size.TryGetInt64(out var s) ? s : -1,
            digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest["sha256:".Length..].ToLowerInvariant() : null,
            checksum.ValueKind == JsonValueKind.Object ? Text(checksum, "url") : null);

        var title = Text(release, "name");
        return new UpdateCheckResult(UpdateCheckStatus.Available, new UpdateInfo(version, tag, title.Length > 0 ? title : tag,
            Text(release, "body"), Text(release, "html_url") is { Length: > 0 } page ? page : ReleasesPage, asset));
    }

    /// <summary>
    /// Downloads the update into <paramref name="directory"/> and checks it. Returns the file; throws
    /// <see cref="InvalidDataException"/> if it doesn't match its checksum (or there is none to check against).
    /// </summary>
    public async Task<string> DownloadAsync(UpdateInfo update, string directory, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var expected = update.Asset.Sha256;
        if (expected is null && update.Asset.ChecksumApiUrl is { } checksumUrl)
        {
            var text = await (await GetAssetAsync(checksumUrl, cancellationToken).ConfigureAwait(false))
                .Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            expected = HexPattern().Match(text) is { Success: true } m ? m.Value.ToLowerInvariant() : null;
        }
        if (expected is null)
        {
            throw new InvalidDataException("This release has no checksum for Haul to check the download against, so it isn't installed.");
        }

        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, Path.GetFileName(update.Asset.Name));
        var partial = target + ".download";
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            stall.CancelAfter(StallTimeout);
            using var response = await GetAssetAsync(update.Asset.ApiUrl, stall.Token).ConfigureAwait(false);
            var total = response.Content.Headers.ContentLength ?? update.Asset.Size;
            await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var file = File.Create(partial);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(StallTimeout);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                received += read;
                if (total > 0)
                {
                    progress?.Report(Math.Min(1, (double)received / total));
                }
            }

            var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (actual != expected)
            {
                throw new InvalidDataException("The downloaded update doesn't match its checksum, so it isn't installed.");
            }
        }
        catch (Exception ex)
        {
            TryDelete(partial);
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException("The download of the update stopped: nothing arrived for a while. Try again later.", ex);
            }
            throw;
        }

        File.Move(partial, target, overwrite: true);
        return target;
    }

    private async Task<HttpResponseMessage> GetAssetAsync(string apiUrl, CancellationToken cancellationToken)
    {
        // GitHub's API address for the file redirects to where it's stored.
        var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} for the update.");
        }
        return response;
    }

    /// <summary>
    /// Puts <paramref name="newExe"/> in place of the running <paramref name="currentExe"/>: Windows lets a running
    /// program be renamed (not overwritten), so the old one becomes <c>Haul.exe.old</c>, removed on the next start.
    /// If the new one can't be put in place, the old one is put back.
    /// </summary>
    public static void Install(string currentExe, string newExe)
    {
        var old = currentExe + ".old";
        if (File.Exists(old))
        {
            File.Delete(old);
        }

        File.Move(currentExe, old);
        try
        {
            File.Move(newExe, currentExe);
        }
        catch
        {
            File.Move(old, currentExe);
            throw;
        }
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

    /// <summary>
    /// Whether the running program is a published single-file Haul.exe, which can replace itself, rather than a
    /// development build (Haul.exe beside Haul.dll and the rest). A single-file exe either loads its code from inside
    /// itself (no location) or unpacks it to a folder of its own under %TEMP%\.net, never beside the exe.
    /// </summary>
    public static bool IsSingleFile(string? processPath, string? assemblyLocation)
    {
        if (string.IsNullOrEmpty(processPath))
        {
            return false;
        }
        if (string.IsNullOrEmpty(assemblyLocation))
        {
            return true;
        }
        return !string.Equals(
            Path.GetFullPath(Path.GetDirectoryName(assemblyLocation)!).TrimEnd('\\', '/'),
            Path.GetFullPath(Path.GetDirectoryName(processPath)!).TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Removes what an update left behind (the old program); quietly leaves it if it's still in use.</summary>
    public static void CleanUp(string currentExe)
    {
        try
        {
            File.Delete(currentExe + ".old");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>"v1.2.0", "1.2", "Haul 1.2.3" → the version; null if there's none.</summary>
    public static Version? ParseVersion(string? tag)
    {
        var match = VersionPattern().Match(tag ?? "");
        return match.Success && Version.TryParse(match.Value, out var v) ? Normalize(v) : null;
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    [GeneratedRegex(@"\d+\.\d+(\.\d+)?")]
    private static partial Regex VersionPattern();

    [GeneratedRegex("[0-9a-fA-F]{64}")]
    private static partial Regex HexPattern();
}
