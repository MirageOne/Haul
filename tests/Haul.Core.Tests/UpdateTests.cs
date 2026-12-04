using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Haul.Core.Updates;

namespace Haul.Core.Tests;

public sealed class UpdateTests : IDisposable
{
    private const string Api = "https://api.github.com/repos/MirageOne/Haul";
    private static readonly byte[] NewExe = Encoding.UTF8.GetBytes("pretend this is Haul 1.2.0");

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static object Asset(int id, string name, byte[]? data = null, bool digest = true) => new
    {
        id,
        name,
        url = $"{Api}/releases/assets/{id}",
        size = data?.Length ?? 10,
        digest = digest && data is not null ? "sha256:" + Sha(data) : null,
    };

    private static string Release(string tag, params object[] assets) => JsonSerializer.Serialize(new
    {
        tag_name = tag,
        name = "Haul " + tag.TrimStart('v'),
        body = "Faster and better.",
        html_url = $"https://github.com/MirageOne/Haul/releases/tag/{tag}",
        assets,
    });

    private sealed class Server
    {
        public string Latest { get; set; } = "";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Dictionary<int, byte[]> Files { get; } = [];
        public List<HttpRequestMessage> Requests { get; } = [];

        public RouteHandler Handler => new(request =>
        {
            Requests.Add(request);
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(Status) { Content = new StringContent(Latest) };
            }
            var id = int.Parse(path[(path.LastIndexOf('/') + 1)..]);
            return Files.TryGetValue(id, out var data) && request.Headers.Accept.ToString() == "application/octet-stream"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
    }

    [Fact]
    public async Task A_newer_release_with_a_build_for_this_PC_is_offered()
    {
        var server = new Server
        {
            Latest = Release("v1.2.0",
                Asset(1, "Haul-1.2.0-arm64.exe", NewExe),
                Asset(2, "Haul-1.2.0-x64.exe", NewExe),
                Asset(3, "Haul-1.2.0-x64.exe.sha256", NewExe)),
        };
        var updater = new Updater(new HttpClient(server.Handler), architecture: "x64");

        var result = await updater.CheckAsync(new Version(1, 1, 3));
        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        var update = result.Update!;
        Assert.Equal(new Version(1, 2, 0), update.Version);
        Assert.Equal("Haul-1.2.0-x64.exe", update.Asset.Name);
        Assert.Equal(Sha(NewExe), update.Asset.Sha256);
        Assert.Equal("Haul 1.2.0", update.Title);
        Assert.Equal("Faster and better.", update.Notes);
        Assert.EndsWith("/tag/v1.2.0", update.PageUrl);

        Assert.Equal(UpdateCheckStatus.UpToDate, (await updater.CheckAsync(new Version(1, 2, 0))).Status);
        Assert.Equal(UpdateCheckStatus.UpToDate, (await updater.CheckAsync(new Version(1, 2, 0, 0))).Status);
        Assert.Equal(UpdateCheckStatus.UpToDate, (await updater.CheckAsync(new Version(2, 0, 0))).Status);
        Assert.Contains("application/vnd.github+json", server.Requests[0].Headers.Accept.ToString());
    }

    [Fact]
    public async Task The_setup_is_never_taken_for_the_program()
    {
        // The release workflow adds Haul-<version>-x64-Setup.exe; swapping that in for Haul.exe would break Haul.
        var setup = Encoding.UTF8.GetBytes("pretend this is the setup");
        var server = new Server
        {
            Latest = Release("v1.2.0",
                Asset(1, "Haul-1.2.0-x64-Setup.exe", setup),
                Asset(2, "Haul-1.2.0-x64-Setup.exe.sha256", setup),
                Asset(3, "Haul-1.2.0-x64.exe", NewExe)),
        };
        var updater = new Updater(new HttpClient(server.Handler), architecture: "x64");
        var update = (await updater.CheckAsync(new Version(1, 0, 0))).Update!;
        Assert.Equal("Haul-1.2.0-x64.exe", update.Asset.Name);
        Assert.Equal(Sha(NewExe), update.Asset.Sha256);

        server.Latest = Release("v1.2.0", Asset(1, "Haul-1.2.0-x64-Setup.exe", setup));
        Assert.Equal(UpdateCheckStatus.NotAvailable, (await updater.CheckAsync(new Version(1, 0, 0))).Status);
    }

    [Fact]
    public async Task No_release_yet_or_no_build_for_this_PC_is_not_an_error()
    {
        var server = new Server { Status = HttpStatusCode.NotFound };
        var updater = new Updater(new HttpClient(server.Handler), architecture: "arm64");
        var result = await updater.CheckAsync(new Version(1, 0, 0));
        Assert.Equal(UpdateCheckStatus.NotAvailable, result.Status);
        Assert.Contains("No release", result.Message);

        server.Status = HttpStatusCode.OK;
        server.Latest = Release("v1.2.0", Asset(2, "Haul-1.2.0-x64.exe", NewExe));
        result = await updater.CheckAsync(new Version(1, 0, 0));
        Assert.Equal(UpdateCheckStatus.NotAvailable, result.Status);
        Assert.Contains("arm64", result.Message);

        server.Status = HttpStatusCode.Forbidden;
        Assert.Equal(UpdateCheckStatus.Failed, (await updater.CheckAsync(new Version(1, 0, 0))).Status);

        server.Status = HttpStatusCode.OK;
        server.Latest = Release("nightly");
        Assert.Equal(UpdateCheckStatus.Failed, (await updater.CheckAsync(new Version(1, 0, 0))).Status);
        server.Latest = "{ not json";
        Assert.Equal(UpdateCheckStatus.Failed, (await updater.CheckAsync(new Version(1, 0, 0))).Status);
    }

    [Theory]
    [InlineData("v1.2.0", "1.2.0")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("Haul 3.10.7", "3.10.7")]
    [InlineData("release-2.0.1-final", "2.0.1")]
    [InlineData("latest", null)]
    public void Tags_give_versions(string tag, string? expected) =>
        Assert.Equal(expected is null ? null : Version.Parse(expected), Updater.ParseVersion(tag));

    [Fact]
    public async Task The_download_is_checked_against_its_checksum()
    {
        var server = new Server { Latest = Release("v1.2.0", Asset(2, "Haul-1.2.0-x64.exe", NewExe)) };
        server.Files[2] = NewExe;
        var updater = new Updater(new HttpClient(server.Handler), architecture: "x64");
        var update = (await updater.CheckAsync(new Version(1, 0, 0))).Update!;

        var reports = new List<double>();
        var file = await updater.DownloadAsync(update, Path.Combine(_dir.Path, "updates"), new Collect(reports));
        Assert.Equal(NewExe, File.ReadAllBytes(file));
        Assert.Equal("Haul-1.2.0-x64.exe", Path.GetFileName(file));
        Assert.Equal(1.0, reports[^1]);

        // Tampered with (or damaged) on the way: refused, and nothing is left behind.
        server.Files[2] = Encoding.UTF8.GetBytes("something else entirely!!");
        var dir = Path.Combine(_dir.Path, "tampered");
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(update, dir));
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task A_download_that_stops_arriving_is_given_up_on()
    {
        var server = new Server { Latest = Release("v1.2.0", Asset(2, "Haul-1.2.0-x64.exe", NewExe)) };
        var updater = new Updater(new HttpClient(server.Handler), architecture: "x64") { StallTimeout = TimeSpan.FromMilliseconds(300) };
        var update = (await updater.CheckAsync(new Version(1, 0, 0))).Update!;

        // A few bytes, then the connection goes quiet without closing.
        var stalling = new Updater(new HttpClient(new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream(NewExe[..5])),
        })), architecture: "x64") { StallTimeout = TimeSpan.FromMilliseconds(300) };
        var dir = Path.Combine(_dir.Path, "stalled");
        var started = DateTime.UtcNow;
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => stalling.DownloadAsync(update, dir));
        Assert.Contains("stopped", error.Message);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Empty(Directory.GetFiles(dir));

        // Cancelling is still cancelling, not a stall.
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var slow = new Updater(new HttpClient(new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream(NewExe[..5])),
        })), architecture: "x64") { StallTimeout = TimeSpan.FromSeconds(30) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.DownloadAsync(update, dir, cancellationToken: cancel.Token));
    }

    [Fact]
    public async Task A_checksum_file_works_and_no_checksum_means_no_install()
    {
        var server = new Server
        {
            Latest = Release("v1.2.0", Asset(2, "Haul-1.2.0-x64.exe", NewExe, digest: false), Asset(3, "Haul-1.2.0-x64.exe.sha256", NewExe, digest: false)),
        };
        server.Files[2] = NewExe;
        server.Files[3] = Encoding.ASCII.GetBytes(Sha(NewExe).ToUpperInvariant() + "  Haul-1.2.0-x64.exe");
        var updater = new Updater(new HttpClient(server.Handler), architecture: "x64");
        var update = (await updater.CheckAsync(new Version(1, 0, 0))).Update!;
        Assert.Null(update.Asset.Sha256);
        Assert.Equal(NewExe, File.ReadAllBytes(await updater.DownloadAsync(update, _dir.Path)));

        server.Latest = Release("v1.2.0", Asset(2, "Haul-1.2.0-x64.exe", NewExe, digest: false));
        update = (await updater.CheckAsync(new Version(1, 0, 0))).Update!;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(update, Path.Combine(_dir.Path, "none")));
        Assert.Contains("no checksum", error.Message);
    }

    [Theory]
    // Published, code loaded from inside the exe.
    [InlineData(@"C:\Users\me\AppData\Local\Programs\Haul\Haul.exe", "", true)]
    // Published, code unpacked to %TEMP%\.net (how Haul's WinUI build runs).
    [InlineData(@"C:\Users\me\AppData\Local\Programs\Haul\Haul.exe", @"C:\Users\me\AppData\Local\Temp\.net\Haul\YACpTvwtLvnT\Haul.dll", true)]
    [InlineData(@"D:\Tools\Haul.exe", @"C:\Users\me\AppData\Local\Temp\.net\Haul\abc\Haul.dll", true)]
    // Development build: Haul.dll right beside Haul.exe.
    [InlineData(@"C:\src\Haul\bin\Debug\win-x64\Haul.exe", @"C:\src\Haul\bin\Debug\win-x64\Haul.dll", false)]
    [InlineData(@"C:\src\Haul\bin\Debug\win-x64\Haul.exe", @"c:\SRC\haul\bin\debug\WIN-X64\Haul.dll", false)]
    [InlineData(null, "", false)]
    public void Only_a_published_single_file_Haul_counts_as_able_to_update_itself(string? exe, string? location, bool expected) =>
        Assert.Equal(expected, Updater.IsSingleFile(exe, location));

    [Fact]
    public void Installing_swaps_the_program_and_puts_it_back_if_that_fails()
    {
        var current = Path.Combine(_dir.Path, "Haul.exe");
        var next = Path.Combine(_dir.Path, "new.exe");
        File.WriteAllText(current, "old");
        File.WriteAllText(next, "new");
        File.WriteAllText(current + ".old", "left from an earlier update");

        Updater.Install(current, next);
        Assert.Equal("new", File.ReadAllText(current));
        Assert.Equal("old", File.ReadAllText(current + ".old"));
        Assert.False(File.Exists(next));

        Updater.CleanUp(current);
        Assert.False(File.Exists(current + ".old"));

        // The new file is missing: the program stays as it was.
        Assert.ThrowsAny<IOException>(() => Updater.Install(current, Path.Combine(_dir.Path, "missing.exe")));
        Assert.Equal("new", File.ReadAllText(current));
        Assert.False(File.Exists(current + ".old"));
    }

    [Fact]
    public void A_running_program_can_be_swapped()
    {
        // Windows won't overwrite a running .exe but lets it be renamed, which is what Install relies on.
        var exe = Path.Combine(_dir.Path, "Waiter.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "timeout.exe"), exe);
        File.WriteAllText(Path.Combine(_dir.Path, "next.exe"), "next");
        using var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "/t 30 /nobreak")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        })!;
        try
        {
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(exe, "overwrite"));
            Updater.Install(exe, Path.Combine(_dir.Path, "next.exe"));
            Assert.Equal("next", File.ReadAllText(exe));
            Updater.CleanUp(exe); // still running: quietly left for the next start
            Assert.True(File.Exists(exe + ".old"));
        }
        finally
        {
            running.Kill();
            running.WaitForExit();
        }
        Updater.CleanUp(exe);
        Assert.False(File.Exists(exe + ".old"));
    }
}

/// <summary>Gives its bytes, then waits forever for more (until cancelled), like a connection that died quietly.</summary>
file sealed class StallingStream(byte[] first) : Stream
{
    private bool _sent;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_sent)
        {
            _sent = true;
            first.CopyTo(buffer);
            return first.Length;
        }
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Collects progress reports as they happen (Progress&lt;T&gt; would post them later).</summary>
file sealed class Collect(List<double> into) : IProgress<double>
{
    public void Report(double value) => into.Add(value);
}
