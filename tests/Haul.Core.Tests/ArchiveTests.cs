using Haul.Core.Archives;

namespace Haul.Core.Tests;

public sealed class ArchiveNameTests
{
    [Theory]
    [InlineData("Movie.part01.rar", "movie|part.rar", 0)]
    [InlineData("Movie.part2.rar", "movie|part.rar", 1)]
    [InlineData("Movie.rar", "movie|rar", 0)]
    [InlineData("Movie.r00", "movie|rar", 1)]
    [InlineData("Movie.r11", "movie|rar", 12)]
    [InlineData("Movie.7z", "movie|7z", 0)]
    [InlineData("Movie.7z.001", "movie|7z.nnn", 0)]
    [InlineData("Movie.7z.003", "movie|7z.nnn", 2)]
    [InlineData("Movie.zip.002", "movie|zip.nnn", 1)]
    [InlineData("Movie.z01", "movie|zip", 0)]
    [InlineData("Movie.zip", "movie|zip", int.MaxValue)]
    [InlineData("src.tar.gz", "src|tgz", 0)]
    [InlineData("src.tgz", "src|tgz", 0)]
    [InlineData("src.tar", "src|tar", 0)]
    public void Recognizes_volumes(string fileName, string key, int index)
    {
        var name = ArchiveNames.Parse(fileName);
        Assert.NotNull(name);
        Assert.Equal(key, name.Key);
        Assert.Equal(index, name.Index);
    }

    [Theory]
    [InlineData("movie.mkv")]
    [InlineData("data.001")]
    [InlineData("setup.exe")]
    [InlineData(".rar")]
    public void Ignores_other_files(string fileName) => Assert.Null(ArchiveNames.Parse(fileName));

    [Fact]
    public void Finds_volumes_in_reading_order()
    {
        using var dir = new TempDir();
        foreach (var name in new[] { "a.zip", "a.z02", "a.z01", "a.r00", "a.rar", "a.r01", "other.zip" })
        {
            File.WriteAllText(Path.Combine(dir.Path, name), "");
        }

        Assert.Equal(["a.z01", "a.z02", "a.zip"], ArchiveNames.FindVolumes(Path.Combine(dir.Path, "a.zip")).Select(Path.GetFileName));
        Assert.Equal(["a.rar", "a.r00", "a.r01"], ArchiveNames.FindVolumes(Path.Combine(dir.Path, "a.r01")).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("../../evil.txt", "evil.txt")]
    [InlineData("/etc/passwd", "etc\\passwd")]
    [InlineData("C:\\Windows\\x.dll", "Windows\\x.dll")]
    [InlineData("docs\\..\\..\\a.txt", "docs\\a.txt")]
    [InlineData("con.txt", "_con.txt")]
    public void Entry_names_stay_inside_the_folder(string key, string expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "haul-root");
        Assert.Equal(Path.Combine(root, expected), ArchiveExtractor.SafePath(root, key));
    }

    [Fact]
    public void Entry_names_with_nothing_usable_are_skipped() => Assert.Null(ArchiveExtractor.SafePath("C:\\x", "../.."));
}

public sealed class ArchiveExtractorTests
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Archives");

    private sealed class OnProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    [Theory]
    [InlineData("plain.zip", 0)]
    [InlineData("plain.7z", 0)]
    [InlineData("Rar5.rar", 0)]
    [InlineData("bundle.tar.gz", 0)]
    [InlineData("wrapped.zip", 1)] // the archive inside is already out and being extracted
    public async Task Stopping_leaves_only_the_archive(string file, double after)
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, file);
        File.Copy(Path.Combine(Fixtures, file), path);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveExtractor.ExtractAsync([path], [],
            new OnProgress(p =>
            {
                if (p >= after)
                {
                    cts.Cancel();
                }
            }), cts.Token));

        Assert.Equal([path], Directory.GetFileSystemEntries(dir.Path));
    }

    [Fact]
    public async Task Stops_in_the_middle_of_a_large_file_in_a_tar()
    {
        using var dir = new TempDir();
        var large = Path.Combine(dir.Path, "large.bin");
        File.WriteAllBytes(large, new byte[20_000_000]);
        var path = Path.Combine(dir.Path, "large.tar");
        using (var tar = new System.Formats.Tar.TarWriter(File.Create(path)))
        {
            tar.WriteEntry(large, "large.bin");
        }
        File.Delete(large);

        using var cts = new CancellationTokenSource();
        var reached = 0.0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveExtractor.ExtractAsync([path], [],
            new OnProgress(p =>
            {
                reached = p;
                cts.Cancel();
            }), cts.Token));

        Assert.InRange(reached, 0, 0.5);
        Assert.Equal([path], Directory.GetFileSystemEntries(dir.Path));
    }

    /// <summary>Copies fixtures into a fresh folder and returns the paths there, in the given order.</summary>
    private static string[] Stage(TempDir dir, params string[] names) =>
        [.. names.Select(n =>
        {
            var target = Path.Combine(dir.Path, n);
            File.Copy(Path.Combine(Fixtures, n), target);
            return target;
        })];

    private static void AssertSampleData(string folder)
    {
        Assert.Equal(300_000, new FileInfo(Path.Combine(folder, "blob.bin")).Length);
        Assert.StartsWith("line 1 of the readme", File.ReadAllText(Path.Combine(folder, "docs", "readme.txt")));
        Assert.Equal("notes", File.ReadAllText(Path.Combine(folder, "notes.txt")).Trim());
    }

    [Theory]
    [InlineData("plain.7z")]
    [InlineData("plain.zip")]
    public async Task Extracts_into_a_folder_named_after_the_archive(string fixture)
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, fixture);

        var result = await ArchiveExtractor.ExtractAsync(volumes, []);

        Assert.Equal(Path.Combine(dir.Path, "plain"), result.OutputPath);
        Assert.Equal(3, result.Files);
        Assert.Null(result.Password);
        AssertSampleData(result.OutputPath);
        Assert.False(Directory.Exists(ArchiveExtractor.WorkFolderFor(volumes[0])));
    }

    [Theory]
    [InlineData("locked.7z")]   // encrypted names (no password check in the format)
    [InlineData("locked.zip")]  // ZipCrypto
    [InlineData("aes.zip")]     // AES-256
    public async Task Tries_saved_passwords(string fixture)
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, fixture);

        var result = await ArchiveExtractor.ExtractAsync(volumes, ["wrong", "also wrong", "secret"]);

        Assert.Equal("secret", result.Password);
        AssertSampleData(result.OutputPath);
    }

    [Theory]
    [InlineData("locked.7z")]
    [InlineData("locked.zip")]
    [InlineData("aes.zip")]
    [InlineData("Rar5.encrypted_filesAndHeader.rar")]
    [InlineData("Rar5.encrypted_filesOnly.rar")]
    [InlineData("Rar.Encrypted.rar")]
    public async Task Reports_a_missing_password_and_leaves_nothing_behind(string fixture)
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, fixture);

        await Assert.ThrowsAsync<ArchivePasswordException>(() => ArchiveExtractor.ExtractAsync(volumes, ["wrong"]));

        Assert.Equal([fixture], Directory.EnumerateFileSystemEntries(dir.Path).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("Rar5.rar", null)]
    [InlineData("Rar.rar", null)]
    [InlineData("Rar5.encrypted_filesAndHeader.rar", "test")]
    [InlineData("Rar5.encrypted_filesOnly.rar", "test")]
    [InlineData("Rar.Encrypted.rar", "test")]
    public async Task Extracts_rar(string fixture, string? password)
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, fixture);

        var result = await ArchiveExtractor.ExtractAsync(volumes, ["nope", "test"]);

        Assert.Equal(password, result.Password);
        Assert.True(result.Files > 0);
        Assert.True(Directory.EnumerateFiles(result.OutputPath, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task Extracts_multi_part_7z()
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, "split.7z.001", "split.7z.002", "split.7z.003");

        var result = await ArchiveExtractor.ExtractAsync(ArchiveNames.FindVolumes(volumes[1]), []);

        Assert.Equal(Path.Combine(dir.Path, "split"), result.OutputPath);
        AssertSampleData(result.OutputPath);
    }

    [Fact]
    public async Task Extracts_multi_part_zip()
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, "splitzip.zip.001", "splitzip.zip.002", "splitzip.zip.003");

        var result = await ArchiveExtractor.ExtractAsync(volumes, []);

        AssertSampleData(result.OutputPath);
    }

    [Theory]
    [InlineData("Rar5.multi.part0{0}.rar", 6)]
    [InlineData("Rar.multi.solid.part0{0}.rar", 6)]
    public async Task Extracts_multi_part_rar(string pattern, int parts)
    {
        using var dir = new TempDir();
        Stage(dir, [.. Enumerable.Range(1, parts).Select(i => string.Format(pattern, i))]);

        var volumes = ArchiveNames.FindVolumes(Path.Combine(dir.Path, string.Format(pattern, 3)));
        Assert.Equal(parts, volumes.Count);

        var result = await ArchiveExtractor.ExtractAsync(volumes, []);
        Assert.True(result.Files > 0);
    }

    [Fact]
    public async Task Extracts_old_style_multi_part_rar()
    {
        using var dir = new TempDir();
        Stage(dir, "Rar2.multi.rar", "Rar2.multi.r00", "Rar2.multi.r01", "Rar2.multi.r02", "Rar2.multi.r03", "Rar2.multi.r04", "Rar2.multi.r05");

        var result = await ArchiveExtractor.ExtractAsync(ArchiveNames.FindVolumes(Path.Combine(dir.Path, "Rar2.multi.rar")), []);

        Assert.True(result.Files > 0);
    }

    [Fact]
    public async Task Reports_missing_parts()
    {
        using var dir = new TempDir();
        Stage(dir, "Rar5.multi.part01.rar", "Rar5.multi.part02.rar", "Rar5.multi.part04.rar");

        var error = await Assert.ThrowsAsync<ArchiveDamagedException>(() =>
            ArchiveExtractor.ExtractAsync(ArchiveNames.FindVolumes(Path.Combine(dir.Path, "Rar5.multi.part01.rar")), []));
        Assert.Contains("missing", error.Message);
    }

    [Fact]
    public async Task Reports_a_cut_off_last_part()
    {
        using var dir = new TempDir();
        Stage(dir, "split.7z.001", "split.7z.002");

        await Assert.ThrowsAsync<ArchiveDamagedException>(() =>
            ArchiveExtractor.ExtractAsync(ArchiveNames.FindVolumes(Path.Combine(dir.Path, "split.7z.001")), []));
        Assert.Equal(2, Directory.GetFileSystemEntries(dir.Path).Length);
    }

    [Fact]
    public async Task Reports_damaged_archives()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "broken.7z");
        File.WriteAllBytes(path, [.. File.ReadAllBytes(Path.Combine(Fixtures, "plain.7z")).Take(5000)]);

        await Assert.ThrowsAsync<ArchiveDamagedException>(() => ArchiveExtractor.ExtractAsync([path], []));
    }

    [Fact]
    public async Task A_single_file_is_not_wrapped_in_a_folder()
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, "onefile.zip");
        File.WriteAllText(Path.Combine(dir.Path, "movie.txt"), "already here");

        var result = await ArchiveExtractor.ExtractAsync(volumes, []);

        Assert.Equal(Path.Combine(dir.Path, "movie (2).txt"), result.OutputPath);
        Assert.Equal("only file", File.ReadAllText(result.OutputPath).Trim());
    }

    [Fact]
    public async Task Extracts_tar_gz()
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, "bundle.tar.gz");

        var progress = new List<double>();
        var result = await ArchiveExtractor.ExtractAsync(volumes, [], new SyncProgress(progress.Add));

        AssertSampleData(result.OutputPath);
        Assert.Equal(1, progress[^1]);
    }

    [Fact]
    public async Task Unpacks_an_archive_wrapped_in_another()
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, "wrapped.zip");

        var result = await ArchiveExtractor.ExtractAsync(volumes, []);

        AssertSampleData(result.OutputPath);
        Assert.False(File.Exists(Path.Combine(dir.Path, "t.tar")));
        Assert.Equal(Path.Combine(dir.Path, "wrapped"), result.OutputPath);
    }

    [Fact]
    public async Task Reports_progress_up_to_done()
    {
        using var dir = new TempDir();
        var volumes = Stage(dir, "plain.zip");

        var progress = new List<double>();
        await ArchiveExtractor.ExtractAsync(volumes, [], new SyncProgress(progress.Add));

        Assert.True(progress.Count > 1);
        Assert.Equal(progress.Order(), progress);
        Assert.Equal(1, progress[^1]);
    }

    [Fact]
    public void Remembers_passwords_encrypted_with_the_last_used_first()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "passwords.dat");

        var store = new PasswordStore(path);
        store.Add("one");
        store.Add("two");
        store.Add("one");

        Assert.DoesNotContain("one", File.ReadAllText(path));
        Assert.Equal(["one", "two"], new PasswordStore(path).Passwords);

        store.Remove("one");
        Assert.Equal(["two"], new PasswordStore(path).Passwords);
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "haul-test-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
