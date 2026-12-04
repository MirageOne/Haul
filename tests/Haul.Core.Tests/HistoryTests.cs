using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly byte[] _data = new byte[120_000];

    public HistoryTests() => new Random(5).NextBytes(_data);

    public void Dispose() => _dir.Dispose();

    private string HistoryPath => Path.Combine(_dir.Path, "history.json");

    private static HistoryEntry Entry(string url, string name, long size, DateTimeOffset at) =>
        new() { Url = url, FileName = name, Directory = @"C:\dl", Size = size, CompletedAt = at };

    [Fact]
    public async Task Finished_downloads_are_recorded_and_stay_after_removal()
    {
        var settings = new HaulSettings { DownloadDirectory = Path.Combine(_dir.Path, "dl"), ConnectionsPerDownload = 1 };
        var history = new HistoryStore(HistoryPath);
        Assert.True(history.IsNew);
        await using var manager = new DownloadManager(new HttpClient(new FakeServer(_data)),
            new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings, history: history);

        var done = new TaskCompletionSource<DownloadItem>();
        manager.Completed += (_, i) => done.TrySetResult(i);
        var item = manager.Add([new DownloadRequest("https://files.test/a/report.pdf") { Package = "Reports" }])[0];
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var entry = Assert.Single(history.Entries);
        Assert.Equal("report.pdf", entry.FileName);
        Assert.Equal("https://files.test/a/report.pdf", entry.Url);
        Assert.Equal(_data.Length, entry.Size);
        Assert.Equal("Reports", entry.Package);
        Assert.Equal(item.FullPath, entry.FullPath);
        Assert.Equal("files.test", entry.Host);

        // Gone from the list, still a duplicate through the history.
        await manager.RemoveAsync([item], deleteFiles: true);
        var duplicate = manager.FindDuplicate(new DownloadRequest("http://files.test/a/report.pdf"));
        Assert.Equal(DuplicateKind.DownloadedBefore, duplicate?.Kind);
        Assert.StartsWith("Downloaded before, ", duplicate!.Describe());

        // Kept on disk, without the computed fields.
        var reopened = new HistoryStore(HistoryPath);
        Assert.False(reopened.IsNew);
        Assert.Equal(entry, Assert.Single(reopened.Entries));
        Assert.DoesNotContain("\"Host\"", File.ReadAllText(HistoryPath));
    }

    [Fact]
    public async Task Nothing_is_recorded_or_matched_when_turned_off()
    {
        var settings = new HaulSettings { DownloadDirectory = Path.Combine(_dir.Path, "dl"), KeepHistory = false };
        var history = new HistoryStore(null);
        history.Add([Entry("https://old.test/x.zip", "x.zip", 10, DateTimeOffset.Now)]);
        await using var manager = new DownloadManager(new HttpClient(new FakeServer(_data)),
            new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings, history: history);

        var done = new TaskCompletionSource();
        manager.Completed += (_, _) => done.TrySetResult();
        manager.Add([new DownloadRequest("https://files.test/b.bin")]);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(history.Entries);
        Assert.Null(manager.FindDuplicate(new DownloadRequest("https://old.test/x.zip")));
    }

    [Fact]
    public void Finds_by_link_or_by_name_and_size()
    {
        var history = new HistoryStore(null);
        var older = Entry("https://a.test/setup.exe", "setup.exe", 5000, DateTimeOffset.Now.AddDays(-3));
        var newer = Entry("https://b.test/dl?id=1", "setup.exe", 5000, DateTimeOffset.Now.AddDays(-1));
        history.Add([older, newer]);

        Assert.Equal(newer, history.Entries[0]); // newest first
        Assert.Equal(older, history.Find("https://A.test/setup.exe#top", null, "other.exe", -1));
        Assert.Equal(newer, history.Find("https://c.test/mirror/setup.exe", null, "SETUP.EXE", 5000));
        Assert.Equal(newer, history.Find("https://short.test/x", "https://b.test/dl?id=1", "x", -1));
        Assert.Null(history.Find("https://c.test/setup.exe", null, "setup.exe", 6000));
        Assert.Null(history.Find("https://c.test/setup.exe", null, "setup.exe", -1)); // a name alone isn't enough
    }

    [Fact]
    public void Remove_clear_and_the_size_cap()
    {
        var history = new HistoryStore(HistoryPath);
        var changes = 0;
        history.Changed += (_, _) => changes++;
        var start = DateTimeOffset.Now.AddDays(-30);
        history.Add(Enumerable.Range(0, HistoryStore.MaxEntries + 5)
            .Select(i => Entry($"https://a.test/{i}", $"f{i}", i + 1, start.AddMinutes(i))));

        Assert.Equal(HistoryStore.MaxEntries, history.Entries.Count);
        Assert.Equal("f" + (HistoryStore.MaxEntries + 4), history.Entries[0].FileName); // the oldest went
        Assert.Null(history.Find("https://a.test/0", null, "f0", 1));

        history.Remove([history.Entries[0].Id]);
        Assert.Equal(HistoryStore.MaxEntries - 1, new HistoryStore(HistoryPath).Entries.Count);

        history.Clear();
        Assert.Empty(new HistoryStore(HistoryPath).Entries);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void A_damaged_file_is_set_aside_not_fatal()
    {
        File.WriteAllText(HistoryPath, "{ not json");
        var history = new HistoryStore(HistoryPath);
        Assert.Empty(history.Entries);
        Assert.True(File.Exists(HistoryPath + ".broken"));
    }
}
