using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class PackageTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static DownloadItem Item(string name, string package, string directory = "C:\\dl") => new()
    {
        Url = "https://example.test/" + name,
        FileName = name,
        Directory = directory,
        Package = package,
    };

    private static byte[] RandomBytes(int size)
    {
        var data = new byte[size];
        new Random(7).NextBytes(data);
        return data;
    }

    [Fact]
    public void Groups_by_package_in_list_order()
    {
        var a1 = Item("a.part1.rar", "Movie");
        var b = Item("b.zip", "");
        var c = Item("c.iso", "Linux");
        var a2 = Item("a.part2.rar", "movie ");
        var d = Item("d.bin", "");

        var groups = Packages.Group([a1, b, c, a2, d]);

        Assert.Equal(4, groups.Count);
        Assert.Equal("Movie", groups[0].Name);
        Assert.Equal([a1, a2], groups[0].Items);
        Assert.True(groups[0].IsPackage);
        Assert.Equal("b.zip", groups[1].Name);
        Assert.False(groups[1].IsPackage);
        Assert.False(groups[2].IsPackage);
        Assert.Equal([d], groups[3].Items);
    }

    private (DownloadManager Manager, HaulSettings Settings, FakeServer Server) NewManager(byte[] data, int speedKBps = 0)
    {
        var settings = new HaulSettings
        {
            DownloadDirectory = Path.Combine(_dir.Path, "dl"),
            ConnectionsPerDownload = 2,
            SpeedLimitKBps = speedKBps,
        };
        var server = new FakeServer(data);
        var manager = new DownloadManager(new HttpClient(server), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings);
        manager.ApplySettings();
        return (manager, settings, server);
    }

    [Fact]
    public async Task Renames_merges_and_splits_packages()
    {
        var (manager, _, _) = NewManager(RandomBytes(1000));
        await using var _m = manager;
        var items = manager.Add(
        [
            new DownloadRequest("https://example.test/1.bin") { Package = "One", Start = false },
            new DownloadRequest("https://example.test/2.bin") { Package = "Two", Start = false },
            new DownloadRequest("https://example.test/3.bin") { Package = "Two", Start = false },
        ]);

        manager.SetPackage(items, "  All  ");
        Assert.Single(Packages.Group(manager.Items));
        Assert.All(manager.Items, i => Assert.Equal("All", i.Package));

        manager.SetPackage([items[2]], "Split");
        Assert.Equal(["All", "Split"], Packages.Group(manager.Items).Select(g => g.Name));
    }

    [Fact]
    public async Task Moves_finished_and_paused_downloads_with_their_files()
    {
        var data = RandomBytes(400_000);
        var (manager, settings, _) = NewManager(data);
        await using var _m = manager;

        var completed = new TaskCompletionSource();
        manager.Completed += (_, _) => completed.TrySetResult();
        var done = manager.Add([new DownloadRequest("https://example.test/done.bin")])[0];
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var paused = manager.Add([new DownloadRequest("https://example.test/later.bin") { Start = false }])[0];
        File.WriteAllBytes(paused.PartPath, [1, 2, 3]);

        // A file of the same name is already in the new folder.
        var target = Path.Combine(_dir.Path, "elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "done.bin"), "other");

        var problems = await manager.MoveAsync([done, paused], target);

        Assert.Empty(problems);
        Assert.Equal(target, done.Directory);
        Assert.Equal("done (2).bin", done.FileName);
        Assert.Equal(data, File.ReadAllBytes(done.FullPath));
        Assert.False(File.Exists(Path.Combine(settings.DownloadDirectory, "done.bin")));
        Assert.Equal("other", File.ReadAllText(Path.Combine(target, "done.bin")));

        Assert.Equal(target, paused.Directory);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(paused.PartPath));
        Assert.Equal(DownloadStatus.Paused, paused.Status);
    }

    [Fact]
    public async Task Moves_a_running_download_and_carries_on_there()
    {
        var data = RandomBytes(1_500_000);
        var (manager, settings, _) = NewManager(data, speedKBps: 300);
        await using var _m = manager;

        var completed = new TaskCompletionSource<DownloadItem>();
        manager.Completed += (_, i) => completed.TrySetResult(i);
        var item = manager.Add([new DownloadRequest("https://example.test/big.bin")])[0];

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (item.ReceivedBytes < 200_000 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.Equal(DownloadStatus.Downloading, item.Status);

        var target = Path.Combine(_dir.Path, "moved");
        Assert.Empty(await manager.MoveAsync([item], target));
        Assert.True(item.Status is DownloadStatus.Queued or DownloadStatus.Connecting or DownloadStatus.Downloading);

        settings.SpeedLimitKBps = 0;
        manager.ApplySettings();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(Path.Combine(target, "big.bin"), item.FullPath);
        Assert.Equal(data, File.ReadAllBytes(item.FullPath));
        Assert.Empty(Directory.EnumerateFiles(settings.DownloadDirectory));
    }

    [Fact]
    public async Task Moves_the_extracted_folder_once_for_a_set()
    {
        var (manager, settings, _) = NewManager(RandomBytes(10));
        await using var _m = manager;
        Directory.CreateDirectory(settings.DownloadDirectory);

        var parts = manager.Add(
        [
            new DownloadRequest("https://example.test/x.part1.rar") { Start = false },
            new DownloadRequest("https://example.test/x.part2.rar") { Start = false },
        ]);
        var output = Path.Combine(settings.DownloadDirectory, "x");
        Directory.CreateDirectory(Path.Combine(output, "sub"));
        File.WriteAllText(Path.Combine(output, "sub", "file.txt"), "hi");
        foreach (var part in parts)
        {
            part.ExtractedTo = output;
        }

        var target = Path.Combine(_dir.Path, "new");
        await manager.MoveAsync(parts, target);

        Assert.All(parts, p => Assert.Equal(Path.Combine(target, "x"), p.ExtractedTo));
        Assert.Equal("hi", File.ReadAllText(Path.Combine(target, "x", "sub", "file.txt")));
        Assert.False(Directory.Exists(output));
    }
}
