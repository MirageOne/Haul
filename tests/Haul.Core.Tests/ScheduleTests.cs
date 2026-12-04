using Haul.Core.Downloads;
using Haul.Core.Settings;

namespace Haul.Core.Tests;

public sealed class ScheduleTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    // 2026-12-04 is a Friday.
    private static readonly DateTime Friday = new(2026, 12, 4);

    private static ScheduleRule Rule(int hour, ScheduleAction action, Weekdays days = Weekdays.Every, int kbps = 0, int minute = 0) =>
        new() { Time = new TimeOnly(hour, minute), Action = action, Days = days, SpeedLimitKBps = kbps };

    /// <summary>The common "only download at night" schedule.</summary>
    private static readonly ScheduleRule[] NightOnly =
    [
        Rule(1, ScheduleAction.StartDownloads),
        Rule(7, ScheduleAction.PauseDownloads),
    ];

    [Fact]
    public void Night_only_holds_during_the_day_and_runs_at_night()
    {
        var day = Schedule.Evaluate(NightOnly, Friday.AddHours(14));
        Assert.True(day.Hold);
        Assert.Equal(Friday.AddHours(7), day.HoldSince);
        Assert.Equal(Friday.AddDays(1).AddHours(1), day.HoldUntil);

        var night = Schedule.Evaluate(NightOnly, Friday.AddHours(3));
        Assert.False(night.Hold);
        Assert.Null(night.HoldUntil);

        // Just after midnight it is still yesterday's 07:00 pause.
        var midnight = Schedule.Evaluate(NightOnly, Friday.AddMinutes(30));
        Assert.True(midnight.Hold);
        Assert.Equal(Friday.AddDays(-1).AddHours(7), midnight.HoldSince);
        Assert.Equal(Friday.AddHours(1), midnight.HoldUntil);
    }

    [Fact]
    public void Rules_only_run_on_their_days()
    {
        var weekendOnly = new[]
        {
            Rule(0, ScheduleAction.StartDownloads, Weekdays.Saturday),
            Rule(0, ScheduleAction.PauseDownloads, Weekdays.Monday),
        };

        // Friday: the last rule that ran was Monday's pause; the next start is tomorrow.
        var friday = Schedule.Evaluate(weekendOnly, Friday.AddHours(12));
        Assert.True(friday.Hold);
        Assert.Equal(new DateTime(2026, 11, 30), friday.HoldSince);
        Assert.Equal(new DateTime(2026, 12, 5), friday.HoldUntil);

        Assert.False(Schedule.Evaluate(weekendOnly, new DateTime(2026, 12, 6, 15, 0, 0)).Hold); // Sunday
    }

    [Fact]
    public void Speed_follows_the_latest_speed_rule()
    {
        var rules = new[]
        {
            Rule(8, ScheduleAction.SpeedLimit, kbps: 500),
            Rule(23, ScheduleAction.SpeedLimit, kbps: 0, minute: 30),
        };

        var evening = Schedule.Evaluate(rules, Friday.AddHours(20));
        Assert.Equal(500, evening.SpeedLimitKBps);
        Assert.Equal(Friday.AddHours(8), evening.SpeedSince);
        Assert.False(evening.Hold);

        var late = Schedule.Evaluate(rules, Friday.AddHours(23).AddMinutes(45));
        Assert.Equal(0, late.SpeedLimitKBps);
    }

    [Fact]
    public void No_rules_or_disabled_rules_change_nothing()
    {
        Assert.Equal(ScheduleState.Nothing, Schedule.Evaluate([], Friday));
        var off = Rule(1, ScheduleAction.PauseDownloads);
        off.Enabled = false;
        Assert.Equal(ScheduleState.Nothing, Schedule.Evaluate([off], Friday.AddHours(5)));
        Assert.Equal(ScheduleState.Nothing, Schedule.Evaluate([Rule(1, ScheduleAction.PauseDownloads, Weekdays.None)], Friday.AddHours(5)));
    }

    [Theory]
    [InlineData(Weekdays.Every, "Every day at 01:00")]
    [InlineData(Weekdays.WorkDays, "Weekdays at 01:00")]
    [InlineData(Weekdays.Weekend, "Weekends at 01:00")]
    [InlineData(Weekdays.Monday | Weekdays.Wednesday, "Mon, Wed at 01:00")]
    public void Describes_rules(Weekdays days, string text) =>
        Assert.Equal(text, Schedule.DescribeWhen(Rule(1, ScheduleAction.StartDownloads, days)));

    [Fact]
    public void Rules_survive_a_settings_round_trip()
    {
        var store = new SettingsStore(Path.Combine(_dir.Path, "settings.json"));
        store.Update(s => s.Schedule.Add(Rule(22, ScheduleAction.SpeedLimit, Weekdays.WorkDays, kbps: 1024, minute: 15)));

        var rule = Assert.Single(new SettingsStore(Path.Combine(_dir.Path, "settings.json")).Current.Schedule);
        Assert.Equal(new TimeOnly(22, 15), rule.Time);
        Assert.Equal(Weekdays.WorkDays, rule.Days);
        Assert.Equal(1024, rule.SpeedLimitKBps);
    }

    [Fact]
    public async Task A_hold_keeps_downloads_queued_and_lets_them_finish_afterwards()
    {
        var data = new byte[1_500_000];
        new Random(3).NextBytes(data);
        var settings = new HaulSettings { DownloadDirectory = _dir.Path, ConnectionsPerDownload = 2, SpeedLimitKBps = 300 };
        await using var manager = new DownloadManager(new HttpClient(new FakeServer(data)),
            new DownloadStore(Path.Combine(_dir.Path, "downloads.json")), () => settings);
        manager.ApplySettings();

        var completed = new TaskCompletionSource<DownloadItem>();
        manager.Completed += (_, i) => completed.TrySetResult(i);
        var running = manager.Add([new DownloadRequest("https://example.test/running.bin")])[0];
        var paused = manager.Add([new DownloadRequest("https://example.test/paused.bin") { Start = false }])[0];

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (running.Status != DownloadStatus.Downloading && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        manager.SetHold(true);
        deadline = DateTime.UtcNow.AddSeconds(10);
        while (running.Status != DownloadStatus.Queued && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(manager.IsHeld);
        Assert.Equal(DownloadStatus.Queued, running.Status);
        await Task.Delay(500);
        Assert.Equal(DownloadStatus.Queued, running.Status); // nothing starts while held
        Assert.True(manager.IsBusy, "queued work keeps the PC awake for the schedule to resume it");

        settings.SpeedLimitKBps = 0;
        manager.ApplySettings();
        manager.SetHold(false);
        var done = await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Same(running, done);
        Assert.Equal(data, File.ReadAllBytes(running.FullPath));
        Assert.Equal(DownloadStatus.Paused, paused.Status); // paused by hand stays paused
    }
}
