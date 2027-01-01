using System.Net;
using Haul.Core.Archives;
using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

/// <summary>Extraction as part of the download queue: waiting for all parts, passwords, cleanup.</summary>
public sealed class ExtractionManagerTests : IDisposable
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Archives");
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>Serves fixture files by name: https://files.test/&lt;name&gt;.</summary>
    private static HttpClient FixtureServer() => new(new RouteHandler(request =>
    {
        var path = Path.Combine(Fixtures, Path.GetFileName(request.RequestUri!.AbsolutePath));
        return File.Exists(path)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(path)) }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }));

    private DownloadManager NewManager(HaulSettings settings, PasswordStore? passwords = null) =>
        new(FixtureServer(), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings, passwords);

    private HaulSettings Settings(bool delete = false) => new()
    {
        DownloadDirectory = Path.Combine(_dir.Path, "dl"),
        ExtractArchives = true,
        DeleteArchiveAfterExtract = delete,
        ConnectionsPerDownload = 1,
    };

    private static Task<DownloadItem> Next(Action<EventHandler<DownloadItem>> subscribe)
    {
        var tcs = new TaskCompletionSource<DownloadItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe((_, item) => tcs.TrySetResult(item));
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Clearing_the_list_keeps_what_is_still_extracting()
    {
        await using var manager = NewManager(Settings());
        var extracted = Next(h => manager.Extracted += h);
        var cleared = new List<ExtractState>();
        // Finished downloading but not extracting yet, and (raised before the work starts) extracting.
        manager.Completed += (_, item) =>
        {
            cleared.Add(item.Extraction);
            manager.ClearCompleted();
        };
        manager.ListChanged += (_, _) =>
        {
            if (manager.Items is [{ Extraction: ExtractState.Extracting }] && !cleared.Contains(ExtractState.Extracting))
            {
                cleared.Add(ExtractState.Extracting);
                manager.ClearCompleted();
            }
        };

        var item = manager.Add([new DownloadRequest("https://files.test/plain.zip")])[0];
        await extracted;

        Assert.Equal([ExtractState.None, ExtractState.Extracting], cleared);
        Assert.Same(item, Assert.Single(manager.Items));
        Assert.Equal(ExtractState.Extracted, item.Extraction);

        await Wait.Until(() => !manager.IsBusy);
        await Wait.Until(() =>
        {
            manager.ClearCompleted();
            return manager.Items.Count == 0;
        });
    }

    /// <summary>Does something once, as soon as an extraction has been set going (before its work starts).</summary>
    private static void WhenExtracting(DownloadManager manager, Action<DownloadItem> action)
    {
        var done = 0;
        manager.ListChanged += (_, _) =>
        {
            if (manager.Items.LastOrDefault(i => i.Extraction == ExtractState.Extracting) is { } item
                && Interlocked.Exchange(ref done, 1) == 0)
            {
                action(item);
            }
        };
    }

    [Fact]
    public async Task Stopping_any_part_stops_the_set_and_keeps_the_archive()
    {
        var settings = Settings(delete: true);
        await using var manager = NewManager(settings);
        var stopped = new TaskCompletionSource();
        var ended = 0;
        manager.Extracted += (_, _) => ended++;
        manager.ExtractionFailed += (_, _) => ended++;
        WhenExtracting(manager, item =>
        {
            manager.StopExtracting(item);
            stopped.TrySetResult();
        });

        var items = manager.Add([.. Enumerable.Range(1, 3).Select(i => new DownloadRequest($"https://files.test/split.7z.00{i}"))]);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Wait.Until(() => !manager.IsBusy);

        Assert.Equal(0, ended);
        Assert.All(items, i =>
        {
            Assert.Equal(ExtractState.None, i.Extraction);
            Assert.True(File.Exists(i.FullPath));
        });
        Assert.Equal(3, Directory.GetFileSystemEntries(settings.DownloadDirectory).Length);

        // Still there to extract when asked.
        var extracted = Next(h => manager.Extracted += h);
        await Wait.Until(() => items.All(manager.IsSettled));
        manager.Extract(items[1]);
        await extracted;
        Assert.All(items, i => Assert.Equal(ExtractState.Extracted, i.Extraction));
    }

    [Fact]
    public async Task Removing_an_archive_stops_extracting_it()
    {
        var settings = Settings();
        await using var manager = NewManager(settings);
        var removed = new TaskCompletionSource<Task>();
        WhenExtracting(manager, item => removed.TrySetResult(manager.RemoveAsync([item], deleteFiles: false)));

        var item = manager.Add([new DownloadRequest("https://files.test/plain.zip")])[0];
        await (await removed.Task.WaitAsync(TimeSpan.FromSeconds(30)));

        // Done with the archive by the time it's removed, so it can be deleted.
        Assert.False(manager.IsBusy);
        Assert.Empty(manager.Items);
        Assert.Equal([item.FullPath], Directory.GetFileSystemEntries(settings.DownloadDirectory));
    }

    [Fact]
    public async Task Waits_for_every_part_then_extracts_and_removes_the_parts()
    {
        var settings = Settings(delete: true);
        await using var manager = NewManager(settings);
        var extracted = Next(h => manager.Extracted += h);

        var completed = 0;
        var twoDone = new TaskCompletionSource();
        manager.Completed += (_, _) =>
        {
            if (Interlocked.Increment(ref completed) == 2)
            {
                twoDone.TrySetResult();
            }
        };

        var items = manager.Add(
        [
            new DownloadRequest("https://files.test/split.7z.001"),
            new DownloadRequest("https://files.test/split.7z.002"),
            new DownloadRequest("https://files.test/split.7z.003") { Start = false },
        ]);

        await twoDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(100);
        Assert.All(items.Take(2), i => Assert.Equal(ExtractState.Waiting, i.Extraction));
        Assert.Equal("Waiting for 1 more part", items[0].ExtractMessage);

        manager.Start(items[2]);
        var lead = await extracted;

        Assert.Same(items[0], lead);
        var output = Path.Combine(settings.DownloadDirectory, "split");
        Assert.All(items, i =>
        {
            Assert.Equal(ExtractState.Extracted, i.Extraction);
            Assert.Equal(output, i.ExtractedTo);
            Assert.False(File.Exists(i.FullPath));
        });
        Assert.Equal(300_000, new FileInfo(Path.Combine(output, "blob.bin")).Length);
    }

    [Fact]
    public async Task Asks_for_a_password_and_remembers_the_one_that_works()
    {
        var passwords = new PasswordStore(Path.Combine(_dir.Path, "passwords.dat"));
        passwords.Add("old guess");
        await using var manager = NewManager(Settings(), passwords);

        var failed = Next(h => manager.ExtractionFailed += h);
        var item = manager.Add([new DownloadRequest("https://files.test/locked.7z")])[0];

        await failed;
        Assert.Equal(ExtractState.NeedsPassword, item.Extraction);
        Assert.Contains("password", item.ExtractMessage);
        Assert.True(File.Exists(item.FullPath));

        var extracted = Next(h => manager.Extracted += h);
        manager.Extract(item, "secret");
        await extracted;

        Assert.Equal(ExtractState.Extracted, item.Extraction);
        Assert.True(File.Exists(item.FullPath), "archives are kept unless the setting says otherwise");
        Assert.Equal(["secret", "old guess"], new PasswordStore(Path.Combine(_dir.Path, "passwords.dat")).Passwords);
    }

    [Fact]
    public async Task Reports_damaged_archives_without_failing_the_download()
    {
        await using var manager = NewManager(Settings());

        var failed = Next(h => manager.ExtractionFailed += h);
        var item = manager.Add([new DownloadRequest("https://files.test/Rar5.multi.part01.rar")])[0];
        await failed;

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(ExtractState.Failed, item.Extraction);
        Assert.Contains("missing", item.ExtractMessage);
    }

    [Fact]
    public async Task Leaves_other_files_alone()
    {
        await using var manager = NewManager(Settings());
        var completed = Next(h => manager.Completed += h);

        var item = manager.Add([new DownloadRequest("https://files.test/plain.zip") { FileName = "data.bin" }])[0];
        await completed;
        await Task.Delay(200);

        Assert.Equal(ExtractState.None, item.Extraction);
        Assert.True(File.Exists(item.FullPath));
    }
}
