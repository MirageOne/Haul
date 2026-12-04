using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Haul.Core.Downloads;
using Haul.Core.Scripts;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

/// <summary>Event scripts: what they're given, how they're started, and when.</summary>
public sealed class ScriptTests : IDisposable
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Archives");
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static Dictionary<string, string> Values(string file) => new()
    {
        ["file"] = file,
        ["name"] = Path.GetFileName(file),
        ["folder"] = Path.GetDirectoryName(file)!,
        ["package"] = "My package",
        ["event"] = "DownloadFinished",
    };

    [Fact]
    public void Placeholders_are_filled_in_after_splitting_so_a_name_cannot_add_arguments()
    {
        var script = new EventScript { Program = @"C:\Tools\scan.exe", Arguments = "--file {file} --pkg \"{package}\" --keep {unknown} {error}" };
        var info = ScriptRunner.Build(script, Values(@"C:\Down loads\a"" --delete everything.zip"));

        Assert.Equal(@"C:\Tools\scan.exe", info.FileName);
        Assert.Equal(["--file", @"C:\Down loads\a"" --delete everything.zip", "--pkg", "My package", "--keep", "{unknown}", ""], info.ArgumentList);
        Assert.Equal("My package", info.Environment["HAUL_PACKAGE"]);
        Assert.Equal("", info.Environment["HAUL_ERROR"]);
        Assert.True(info.CreateNoWindow);
    }

    [Fact]
    public void Powershell_scripts_run_through_powershell()
    {
        var info = ScriptRunner.Build(new EventScript { Program = @"""C:\S\after.ps1""", Arguments = "{name}" }, Values(@"C:\D\x y.zip"));
        Assert.EndsWith("powershell.exe", info.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", @"C:\S\after.ps1", "x y.zip"], info.ArgumentList);
    }

    private static async Task<int?> Run(ProcessStartInfo info)
    {
        using var process = Process.Start(info)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return process.ExitCode;
    }

    [Fact]
    public async Task A_batch_file_gets_its_values_and_a_file_name_cannot_run_commands()
    {
        var bat = Path.Combine(_dir.Path, "my script.cmd");
        var output = Path.Combine(_dir.Path, "out.txt");
        File.WriteAllText(bat, "@echo off\r\n>\"%~dp0out.txt\" echo(%*\r\n>>\"%~dp0out.txt\" echo(%HAUL_PACKAGE%\r\n");

        var canary = Path.Combine(_dir.Path, "hacked.txt");
        var nasty = Path.Combine(_dir.Path, $"x\" & echo hacked > \"{canary}\" & \".zip");
        var info = ScriptRunner.Build(new EventScript { Program = bat, Arguments = "{file} {package}" }, Values(nasty));
        Assert.Equal(0, await Run(info));

        var lines = File.ReadAllLines(output);
        Assert.Contains("& echo hacked", lines[0]);
        Assert.Contains("\"My package\"", lines[0]);
        Assert.Equal("My package", lines[1]);
        Assert.False(File.Exists(canary), "the name stayed inside its quotes");
    }

    [Fact]
    public async Task A_powershell_script_gets_its_arguments_and_environment()
    {
        var ps1 = Path.Combine(_dir.Path, "after.ps1");
        File.WriteAllText(ps1, "param($File, $Package)\r\n\"$File|$Package|$env:HAUL_NAME\" | Set-Content -Path (Join-Path $PSScriptRoot 'out.txt')\r\nexit 3\r\n");

        var info = ScriptRunner.Build(new EventScript { Program = ps1, Arguments = "{file} {package}" }, Values(@"C:\D\big file.zip"));
        Assert.Equal(3, await Run(info));
        Assert.Equal(@"C:\D\big file.zip|My package|big file.zip", File.ReadAllText(Path.Combine(_dir.Path, "out.txt")).Trim());
    }

    // ---- when scripts run

    private sealed class Recorder
    {
        public ConcurrentQueue<ProcessStartInfo> Runs { get; } = new();

        public Task<int?> Run(ProcessStartInfo info)
        {
            Runs.Enqueue(info);
            return Task.FromResult<int?>(0);
        }

        public List<string> Events => [.. Runs.Select(r => r.Environment["HAUL_EVENT"]!)];

        public List<ProcessStartInfo> Of(ScriptEvent e) => [.. Runs.Where(r => r.Environment["HAUL_EVENT"] == e.ToString())];
    }

    private HaulSettings NewSettings(params ScriptEvent[] events) => new()
    {
        DownloadDirectory = Path.Combine(_dir.Path, "dl"),
        AutoRetries = 0,
        Scripts = [.. events.Select(e => new EventScript { Event = e, Program = "run.exe", Arguments = "{file}" })],
    };

    private static async Task Until(Func<bool> condition, string what, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }
            await Task.Delay(20);
        }
    }

    private DownloadManager NewManager(HttpMessageHandler handler, HaulSettings settings) =>
        new(new HttpClient(handler), new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings);

    private static RouteHandler Files() => new(request =>
    {
        var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
        var path = Path.Combine(Fixtures, name);
        return name == "missing.bin" ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : File.Exists(path) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(path)) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1000]) };
    });

    [Fact]
    public async Task Finished_failed_and_all_finished_scripts_run_with_the_download()
    {
        var settings = NewSettings(ScriptEvent.DownloadFinished, ScriptEvent.DownloadFailed, ScriptEvent.AllFinished);
        await using var manager = NewManager(Files(), settings);
        var recorder = new Recorder();
        using var runner = new ScriptRunner(manager, () => settings, Path.Combine(_dir.Path, "scripts.log"), recorder.Run);

        var ok = manager.Add([new DownloadRequest("https://files.test/plain.bin")])[0];
        var gone = manager.Add([new DownloadRequest("https://files.test/missing.bin")])[0];
        await Until(() => recorder.Of(ScriptEvent.AllFinished).Count == 1, "all finished");

        var finished = Assert.Single(recorder.Of(ScriptEvent.DownloadFinished));
        Assert.Equal([ok.FullPath], finished.ArgumentList);
        Assert.Equal(ok.Url, finished.Environment["HAUL_URL"]);
        var failed = Assert.Single(recorder.Of(ScriptEvent.DownloadFailed));
        Assert.Equal(gone.FileName, failed.Environment["HAUL_NAME"]);
        Assert.NotEqual("", failed.Environment["HAUL_ERROR"]);
        Assert.Contains("Download finished", File.ReadAllText(Path.Combine(_dir.Path, "scripts.log")));
    }

    [Fact]
    public async Task A_package_script_runs_once_everything_in_it_is_downloaded_and_extracted()
    {
        var settings = NewSettings(ScriptEvent.PackageFinished, ScriptEvent.ExtractionFinished);
        settings.ExtractArchives = true;
        settings.Scripts.Add(new EventScript { Event = ScriptEvent.PackageFinished, Program = "off.exe", Enabled = false });
        await using var manager = NewManager(Files(), settings);
        var recorder = new Recorder();
        using var runner = new ScriptRunner(manager, () => settings, null, recorder.Run);

        manager.Add([
            new DownloadRequest("https://files.test/plain.zip") { Package = "Stuff", Start = false },
            new DownloadRequest("https://files.test/readme.txt") { Package = "Stuff", Start = false },
        ]);
        manager.StartAll();
        await Until(() => recorder.Of(ScriptEvent.PackageFinished).Count == 1, "the package");
        await Task.Delay(300);

        var package = Assert.Single(recorder.Of(ScriptEvent.PackageFinished));
        Assert.Equal("run.exe", package.FileName); // not the one turned off
        Assert.Equal("Stuff", package.Environment["HAUL_PACKAGE"]);
        Assert.Equal("2", package.Environment["HAUL_COUNT"]);
        Assert.NotEqual("", package.Environment["HAUL_EXTRACTED"]);
        Assert.Single(recorder.Of(ScriptEvent.ExtractionFinished));
        Assert.True(manager.Items.All(i => i.Status == DownloadStatus.Completed && i.Extraction != ExtractState.Extracting));
        Assert.Equal(["ExtractionFinished", "PackageFinished"], recorder.Events); // in the order they happened
    }

    [Fact]
    public async Task Pausing_what_is_left_is_not_all_finished()
    {
        var settings = NewSettings(ScriptEvent.AllFinished);
        settings.SpeedLimitKBps = 64;
        var server = new FakeServer(new byte[2 << 20]);
        await using var manager = NewManager(server, settings);
        manager.ApplySettings();
        var recorder = new Recorder();
        using var runner = new ScriptRunner(manager, () => settings, null, recorder.Run);

        var item = manager.Add([new DownloadRequest("https://a.test/slow.bin")])[0];
        await Until(() => item.ReceivedBytes > 0, "progress");
        manager.Pause(item);
        await Until(() => !manager.IsBusy, "the pause");
        await Task.Delay(300);
        Assert.Empty(recorder.Runs);
    }
}
