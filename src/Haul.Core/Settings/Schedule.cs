namespace Haul.Core.Settings;

[Flags]
public enum Weekdays
{
    None = 0,
    Monday = 1,
    Tuesday = 2,
    Wednesday = 4,
    Thursday = 8,
    Friday = 16,
    Saturday = 32,
    Sunday = 64,
    WorkDays = Monday | Tuesday | Wednesday | Thursday | Friday,
    Weekend = Saturday | Sunday,
    Every = WorkDays | Weekend,
}

public enum ScheduleAction
{
    /// <summary>Lets the queue run again.</summary>
    StartDownloads,

    /// <summary>Holds the queue: nothing downloads until a start rule (or the user) lets it go.</summary>
    PauseDownloads,

    /// <summary>Changes the speed limit (0 = unlimited).</summary>
    SpeedLimit,
}

/// <summary>"On these days at this time, do this."</summary>
public sealed class ScheduleRule
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public bool Enabled { get; set; } = true;

    public Weekdays Days { get; set; } = Weekdays.Every;

    public TimeOnly Time { get; set; }

    public ScheduleAction Action { get; set; }

    /// <summary>For <see cref="ScheduleAction.SpeedLimit"/>; 0 = unlimited.</summary>
    public int SpeedLimitKBps { get; set; }

    public ScheduleRule Clone() => (ScheduleRule)MemberwiseClone();

    /// <summary>Whether the rule runs on the given day of the week.</summary>
    public bool RunsOn(DayOfWeek day) => Days.HasFlag(day switch
    {
        DayOfWeek.Monday => Weekdays.Monday,
        DayOfWeek.Tuesday => Weekdays.Tuesday,
        DayOfWeek.Wednesday => Weekdays.Wednesday,
        DayOfWeek.Thursday => Weekdays.Thursday,
        DayOfWeek.Friday => Weekdays.Friday,
        DayOfWeek.Saturday => Weekdays.Saturday,
        _ => Weekdays.Sunday,
    });

    /// <summary>The latest time at or before <paramref name="now"/> that the rule ran, within the past week.</summary>
    public DateTime? Last(DateTime now)
    {
        if (Days == Weekdays.None)
        {
            return null;
        }

        for (var back = 0; back <= 7; back++)
        {
            var day = now.Date.AddDays(-back);
            var at = day + Time.ToTimeSpan();
            if (at <= now && RunsOn(day.DayOfWeek))
            {
                return at;
            }
        }
        return null;
    }

    /// <summary>The next time after <paramref name="now"/> that the rule runs.</summary>
    public DateTime? Next(DateTime now)
    {
        if (Days == Weekdays.None)
        {
            return null;
        }

        for (var ahead = 0; ahead <= 7; ahead++)
        {
            var day = now.Date.AddDays(ahead);
            var at = day + Time.ToTimeSpan();
            if (at > now && RunsOn(day.DayOfWeek))
            {
                return at;
            }
        }
        return null;
    }
}

/// <summary>Where the schedule says things should stand right now.</summary>
/// <param name="Hold">Whether downloads should be on hold (the latest start/pause rule was a pause).</param>
/// <param name="HoldSince">When the hold began; identifies it, so "start anyway" lasts only until the next pause.</param>
/// <param name="HoldUntil">The next start rule, if any.</param>
/// <param name="SpeedLimitKBps">The speed limit set by the latest speed rule, if there are any.</param>
/// <param name="SpeedSince">When that speed rule ran.</param>
public sealed record ScheduleState(bool Hold, DateTime? HoldSince, DateTime? HoldUntil, int? SpeedLimitKBps, DateTime? SpeedSince)
{
    public static readonly ScheduleState Nothing = new(false, null, null, null, null);
}

public static class Schedule
{
    /// <summary>Works out what the schedule wants at <paramref name="now"/>, from the latest rule of each kind.</summary>
    public static ScheduleState Evaluate(IEnumerable<ScheduleRule> rules, DateTime now)
    {
        var active = rules.Where(r => r.Enabled).ToList();

        // Start and pause rules decide together: the most recent one wins.
        var queueRules = active.Where(r => r.Action is ScheduleAction.StartDownloads or ScheduleAction.PauseDownloads).ToList();
        var lastQueue = queueRules
            .Select(r => (Rule: r, At: r.Last(now)))
            .Where(x => x.At is not null)
            .OrderByDescending(x => x.At)
            .ThenBy(x => x.Rule.Action == ScheduleAction.StartDownloads ? 0 : 1) // a tie lets downloads run
            .FirstOrDefault();

        var hold = lastQueue.Rule?.Action == ScheduleAction.PauseDownloads;
        DateTime? holdUntil = hold
            ? queueRules.Where(r => r.Action == ScheduleAction.StartDownloads).Select(r => r.Next(now)).Where(t => t is not null).Min()
            : null;

        var lastSpeed = active
            .Where(r => r.Action == ScheduleAction.SpeedLimit)
            .Select(r => (Rule: r, At: r.Last(now)))
            .Where(x => x.At is not null)
            .OrderByDescending(x => x.At)
            .FirstOrDefault();

        return new ScheduleState(hold, hold ? lastQueue.At : null, holdUntil, lastSpeed.Rule?.SpeedLimitKBps, lastSpeed.At);
    }

    /// <summary>"Weekdays at 01:00", "Every day at 07:30", "Mon, Wed at 22:00".</summary>
    public static string DescribeWhen(ScheduleRule rule)
    {
        var days = rule.Days switch
        {
            Weekdays.Every => "Every day",
            Weekdays.WorkDays => "Weekdays",
            Weekdays.Weekend => "Weekends",
            Weekdays.None => "Never",
            _ => string.Join(", ", Enum.GetValues<Weekdays>()
                .Where(d => d is not (Weekdays.None or Weekdays.WorkDays or Weekdays.Weekend or Weekdays.Every) && rule.Days.HasFlag(d))
                .Select(d => d.ToString()[..3])),
        };
        return $"{days} at {rule.Time.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}";
    }
}
