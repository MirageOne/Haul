using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Haul.Core.Checksums;
using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class ChecksumFileTests
{
    [Theory]
    [InlineData("game.sfv", true)]
    [InlineData("SHA256SUMS", true)]
    [InlineData("sha512sums.txt", true)]
    [InlineData("MD5SUMS", true)]
    [InlineData("setup.exe.sha256", true)]
    [InlineData("files.md5", true)]
    [InlineData("SHA256SUMS.asc", false)]
    [InlineData("notes.txt", false)]
    [InlineData("movie.mkv", false)]
    public void Recognises_checksum_files(string name, bool expected) => Assert.Equal(expected, ChecksumFile.IsChecksumFile(name));

    [Fact]
    public void Reads_sfv()
    {
        var entries = ChecksumFile.Parse("set.sfv", "; made by some tool\r\nMovie.part1.rar 1A2B3C4D\r\nwith spaces.part2.rar  0000ffff\r\nbroken line\r\n");
        Assert.Equal(
            [new ChecksumEntry("Movie.part1.rar", "crc32", "1a2b3c4d"), new ChecksumEntry("with spaces.part2.rar", "crc32", "0000ffff")],
            entries);
    }

    [Fact]
    public void Reads_the_sha256sum_format_text_and_binary_mode()
    {
        var a = new string('a', 64);
        var b = new string('b', 64);
        var entries = ChecksumFile.Parse("SHA256SUMS", $"{a}  app-1.0.tar.gz\n{b} *dist/app-1.0.zip\n# comment\n");
        Assert.Equal([new ChecksumEntry("app-1.0.tar.gz", "sha256", a), new ChecksumEntry("app-1.0.zip", "sha256", b)], entries);
    }

    [Fact]
    public void Tells_the_algorithm_from_the_hash_length_when_the_name_doesnt_say()
    {
        var md5 = new string('C', 32);
        var sha1 = new string('d', 40);
        var entries = ChecksumFile.Parse("checksums.md5sum", $"{md5}  a.bin");
        Assert.Equal("md5", Assert.Single(entries).Algorithm);
        Assert.Equal(md5.ToLowerInvariant(), entries[0].Hash);

        // A file named for SHA-256 with a hash of another length is ignored rather than misread.
        Assert.Empty(ChecksumFile.Parse("SHA256SUMS", $"{sha1}  a.bin"));
    }

    [Fact]
    public void Reads_the_bsd_format()
    {
        var hash = new string('e', 128);
        var entries = ChecksumFile.Parse("CHECKSUM.sha512", $"SHA512 (image.iso) = {hash}\nSHA-256 (other.iso) = {new string('f', 64)}");
        Assert.Equal(new ChecksumEntry("image.iso", "sha512", hash), entries[0]);
        Assert.Equal("sha256", entries[1].Algorithm);
    }

    [Fact]
    public void A_file_with_only_a_hash_is_for_the_file_its_named_after()
    {
        var hash = new string('0', 64);
        Assert.Equal([new ChecksumEntry("setup.exe", "sha256", hash)], ChecksumFile.Parse("setup.exe.sha256", hash + "\r\n"));
        Assert.Equal([new ChecksumEntry("setup.exe", "sha256", hash)], ChecksumFile.Parse("setup.exe.sha256", $"{hash}  setup.exe"));
    }

    [Fact]
    public async Task Hashes_files()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "f");
        File.WriteAllText(path, "123456789");

        // The standard check values.
        Assert.Equal("cbf43926", await FileHash.ComputeAsync(path, "crc32", null, default));
        Assert.Equal("25f9e794323b453885f5181f1b624d0b", await FileHash.ComputeAsync(path, "md5", null, default));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("123456789"u8)), await FileHash.ComputeAsync(path, "sha256", null, default));
        Assert.Equal(Convert.ToHexStringLower(SHA1.HashData("123456789"u8)), await FileHash.ComputeAsync(path, "SHA1", null, default));
    }
}

/// <summary>Checksum files in the download queue.</summary>
public sealed class ChecksumManagerTests : IDisposable
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Archives");
    private readonly TempDir _dir = new();
    private readonly ConcurrentDictionary<string, byte[]> _files = new();

    public ChecksumManagerTests()
    {
        _files["a.bin"] = RandomBytes(1, 200_000);
        _files["b.bin"] = RandomBytes(2, 50_000);
    }

    public void Dispose() => _dir.Dispose();

    private static byte[] RandomBytes(int seed, int length)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private HaulSettings NewSettings() => new()
    {
        DownloadDirectory = Path.Combine(_dir.Path, "dl"),
        ConnectionsPerDownload = 1,
    };

    private DownloadManager NewManager(HaulSettings settings) => new(
        new HttpClient(new RouteHandler(request =>
            _files.TryGetValue(Path.GetFileName(request.RequestUri!.AbsolutePath), out var data)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                : new HttpResponseMessage(HttpStatusCode.NotFound))),
        new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings);

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }
            await Task.Delay(20);
        }
    }

    private static DownloadRequest Get(string name, bool start = true) => new("https://files.test/" + name) { Start = start };

    [Fact]
    public async Task A_checksum_file_downloaded_first_checks_the_files_that_follow()
    {
        _files["SHA256SUMS"] = Encoding.UTF8.GetBytes($"{Sha256(_files["a.bin"])}  a.bin\n{new string('0', 64)}  b.bin\n");
        var settings = NewSettings();
        await using var manager = NewManager(settings);
        var failed = new ConcurrentBag<DownloadItem>();
        manager.ChecksumFailed += (_, i) => failed.Add(i);

        var sums = manager.Add([Get("SHA256SUMS")])[0];
        await Until(() => sums.Status == DownloadStatus.Completed, "the checksum file");
        var items = manager.Add([Get("a.bin"), Get("b.bin")]);
        await Until(() => items.All(i => i.Verification is VerifyState.Passed or VerifyState.Failed), "the checks");

        Assert.Equal(VerifyState.Passed, items[0].Verification);
        Assert.Equal("SHA-256 matches SHA256SUMS", items[0].VerifyMessage);
        Assert.Equal(VerifyState.Failed, items[1].Verification);
        Assert.Equal("Doesn't match its SHA-256 checksum in SHA256SUMS. The file may be damaged.", items[1].VerifyMessage);
        Assert.Same(items[1], Assert.Single(failed));
        Assert.Equal(DownloadStatus.Completed, items[1].Status); // the file stays; it's up to the user
        Assert.True(manager.HasChecksum(items[0]));
        Assert.Equal(VerifyState.None, sums.Verification);
    }

    [Fact]
    public async Task A_checksum_file_that_arrives_later_checks_files_already_downloaded()
    {
        var settings = NewSettings();
        await using var manager = NewManager(settings);
        var items = manager.Add([Get("a.bin"), Get("b.bin")]);
        await Until(() => items.All(i => i.Status == DownloadStatus.Completed), "the downloads");
        Assert.All(items, i => Assert.Equal(VerifyState.None, i.Verification));
        Assert.False(manager.HasChecksum(items[0]));

        var crc = await FileHash.ComputeAsync(items[0].FullPath, "crc32", null, default);
        _files["set.sfv"] = Encoding.UTF8.GetBytes($"; files\r\na.bin {crc.ToUpperInvariant()}\r\n");
        manager.Add([Get("set.sfv")]);

        await Until(() => items[0].Verification == VerifyState.Passed, "the check");
        Assert.Equal("CRC32 matches set.sfv", items[0].VerifyMessage);
        Assert.Equal(VerifyState.None, items[1].Verification); // not listed
    }

    [Fact]
    public async Task A_damaged_archive_is_not_extracted_until_it_downloads_again_correctly()
    {
        var good = File.ReadAllBytes(Path.Combine(Fixtures, "plain.zip"));
        var damaged = (byte[])good.Clone();
        damaged[damaged.Length / 2] ^= 0xFF;
        _files["plain.zip"] = damaged;
        _files["plain.zip.sha256"] = Encoding.UTF8.GetBytes(Sha256(good));

        var settings = NewSettings();
        settings.ExtractArchives = true;
        await using var manager = NewManager(settings);
        var sums = manager.Add([Get("plain.zip.sha256")])[0];
        await Until(() => sums.Status == DownloadStatus.Completed, "the checksum file");

        var zip = manager.Add([Get("plain.zip")])[0];
        await Until(() => zip.Verification == VerifyState.Failed && zip.Extraction == ExtractState.Failed, "the failed check");
        Assert.Equal("plain.zip doesn't match its checksum. Download it again first.", zip.ExtractMessage);

        _files["plain.zip"] = good; // the server sends it intact this time
        manager.DownloadAgain(zip);
        await Until(() => zip.Extraction is ExtractState.Extracted or ExtractState.Failed, "the extraction");

        Assert.Equal(VerifyState.Passed, zip.Verification);
        Assert.Equal(ExtractState.Extracted, zip.Extraction);
        Assert.Equal("plain.zip", zip.FileName); // the damaged copy was replaced, not kept beside it
    }

    [Fact]
    public async Task Check_again_and_turning_it_off()
    {
        _files["a.bin.md5"] = Encoding.UTF8.GetBytes(Convert.ToHexStringLower(MD5.HashData(_files["a.bin"])));
        var settings = NewSettings();
        settings.VerifyChecksums = false;
        await using var manager = NewManager(settings);

        var sums = manager.Add([Get("a.bin.md5")])[0];
        await Until(() => sums.Status == DownloadStatus.Completed, "the checksum file");
        var item = manager.Add([Get("a.bin")])[0];
        await Until(() => item.Status == DownloadStatus.Completed, "the download");
        await Task.Delay(200);
        Assert.Equal(VerifyState.None, item.Verification); // off: nothing checked

        // Checking by hand still works, and catches a file changed on disk.
        Assert.True(manager.CheckAgain(item));
        await Until(() => item.Verification == VerifyState.Passed, "the check");
        File.AppendAllText(item.FullPath, "x");
        manager.CheckAgain(item);
        await Until(() => item.Verification == VerifyState.Failed, "the second check");
    }

    [Fact]
    public async Task Results_survive_a_restart()
    {
        _files["SHA256SUMS"] = Encoding.UTF8.GetBytes($"{Sha256(_files["a.bin"])}  a.bin\n");
        var settings = NewSettings();
        await using (var manager = NewManager(settings))
        {
            manager.Add([Get("SHA256SUMS")]);
            var item = manager.Add([Get("a.bin")])[0];
            await Until(() => item.Verification == VerifyState.Passed, "the check");
            item.Extraction = ExtractState.Extracted; // stand-ins: these were not saved before
            item.ExtractedTo = Path.Combine(_dir.Path, "out");
            manager.Save();
        }

        await using var reloaded = NewManager(settings);
        reloaded.Load();
        var saved = reloaded.Items.Single(i => i.FileName == "a.bin");
        Assert.Equal(VerifyState.Passed, saved.Verification);
        Assert.Equal("SHA-256 matches SHA256SUMS", saved.VerifyMessage);
        Assert.Equal(ExtractState.Extracted, saved.Extraction);
        Assert.Equal(Path.Combine(_dir.Path, "out"), saved.ExtractedTo);
    }
}
