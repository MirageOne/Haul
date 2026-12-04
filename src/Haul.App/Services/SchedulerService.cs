using Haul.Core.Settings;

namespace Haul.Services;

/// <summary>
/// Applies the schedule: holds or releases the queue and sets the speed limit as rules come due. It checks
/// every few seconds, so it also catches up after the PC wakes or the clock changes. The PC has to be on
/// for a rule to run; while downloads wait on hold, Haul keeps it awake (if that setting is on).
/// </summary>
public static class SchedulerService
{
    private static readonly Lock Gate = new();
    private static Timer? _timer;
    private static DateTime? _ignoredHold;
    private static DateTime? _appliedSpeed;

    /// <summary>What the schedule says right now.</summary>
    public static ScheduleState State { get; private set; } = ScheduleState.Nothing;

    /// <summary>Raised on a worker thread after the schedule was applied.</summary>
    public static event EventHandler? Changed;

    public static void Initialize()
    {
        // Applied before the saved downloads load, so nothing starts that the schedule holds back.
        Apply();
        AppServices.Settings.Changed += (_, _) => Apply();
        _timer = new Timer(_ => Apply(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public static void Shutdown() => _timer?.Dispose();

    /// <summary>Lets downloads run despite the current hold, until the next pause rule.</summary>
    public static void StartAnyway()
    {
        lock (Gate)
        {
            _ignoredHold = State.HoldSince;
        }
        Apply();
    }

    private static void Apply()
    {
        ScheduleState state;
        int? speed = null;
        lock (Gate)
        {
            state = Schedule.Evaluate(AppServices.Settings.Current.Schedule, DateTime.Now);
            State = state;

            // A speed rule applies once, when it comes due; changing the limit by hand afterwards sticks.
            if (state.SpeedSince is { } since && since != _appliedSpeed)
            {
                _appliedSpeed = since;
                speed = state.SpeedLimitKBps;
            }
        }

        AppServices.Downloads.SetHold(state.Hold && state.HoldSince != _ignoredHold);
        if (speed is { } kbps && AppServices.Settings.Current.SpeedLimitKBps != kbps)
        {
            AppServices.Settings.Update(s => s.SpeedLimitKBps = kbps);
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>"Sat 01:00", "today at 01:00", "tomorrow at 01:00".</summary>
    public static string When(DateTime at)
    {
        var time = at.ToString("t");
        var days = (at.Date - DateTime.Today).Days;
        return days switch
        {
            0 => $"today at {time}",
            1 => $"tomorrow at {time}",
            _ => $"{at:dddd} at {time}",
        };
    }
}
