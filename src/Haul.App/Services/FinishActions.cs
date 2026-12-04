namespace Haul.Services;

public enum FinishAction
{
    None,
    CloseHaul,
    Sleep,
    Hibernate,
    ShutDown,
}

/// <summary>
/// What to do once every download has finished (and nothing is being retried or extracted), and keeping
/// the PC awake until then. The chosen action applies once and is then cleared, so the PC never shuts
/// down by surprise on a later day.
/// </summary>
public static class FinishActions
{
    public static FinishAction Current { get; private set; }

    /// <summary>Raised on the thread that changed <see cref="Current"/>.</summary>
    public static event EventHandler? Changed;

    /// <summary>The actions this PC supports, "do nothing" first.</summary>
    public static IReadOnlyList<FinishAction> Available { get; } = BuildAvailable();

    public static void Set(FinishAction action)
    {
        if (Current == action)
        {
            return;
        }
        Current = action;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static string Label(FinishAction action) => action switch
    {
        FinishAction.CloseHaul => "Close Haul",
        FinishAction.Sleep => "Sleep",
        FinishAction.Hibernate => "Hibernate",
        FinishAction.ShutDown => "Shut down",
        _ => "Do nothing",
    };

    /// <summary>"then shut down", for status lines.</summary>
    public static string? Then(FinishAction action) => action switch
    {
        FinishAction.CloseHaul => "then close Haul",
        FinishAction.Sleep => "then sleep",
        FinishAction.Hibernate => "then hibernate",
        FinishAction.ShutDown => "then shut down",
        _ => null,
    };

    public static void Initialize()
    {
        AppServices.Downloads.BusyChanged += (_, busy) =>
        {
            UpdateKeepAwake();
            if (!busy && Current != FinishAction.None)
            {
                App.MainWindow?.DispatcherQueue.TryEnqueue(() => _ = App.MainWindow.RunFinishActionAsync(Current));
            }
        };
        AppServices.Settings.Changed += (_, _) => UpdateKeepAwake();
        UpdateKeepAwake();
    }

    public static void Shutdown() => PowerService.KeepAwake(false);

    private static void UpdateKeepAwake() =>
        PowerService.KeepAwake(AppServices.Settings.Current.KeepAwake && AppServices.Downloads.IsBusy);

    /// <summary>Carries out the action. Returns false if it could not be done.</summary>
    public static bool Execute(FinishAction action)
    {
        // Progress is saved every few seconds anyway; save now so nothing is lost if Windows goes down.
        AppServices.Downloads.Save();
        switch (action)
        {
            case FinishAction.CloseHaul:
                App.MainWindow?.ExitApp();
                return true;
            case FinishAction.Sleep:
                return PowerService.Sleep();
            case FinishAction.Hibernate:
                return PowerService.Hibernate();
            case FinishAction.ShutDown:
                try
                {
                    PowerService.ShutDown();
                    return true;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    return false;
                }
            default:
                return true;
        }
    }

    private static List<FinishAction> BuildAvailable()
    {
        var list = new List<FinishAction> { FinishAction.None, FinishAction.CloseHaul };
        if (PowerService.CanSleep)
        {
            list.Add(FinishAction.Sleep);
        }
        if (PowerService.CanHibernate)
        {
            list.Add(FinishAction.Hibernate);
        }
        list.Add(FinishAction.ShutDown);
        return list;
    }
}
