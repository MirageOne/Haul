using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Haul;

/// <summary>
/// Keeps Haul to one running copy: launching it again (for example with links on the command line)
/// hands the links to the copy that is already open and brings it to the front.
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // Started by an update: let the old Haul close first, or this one would just hand over to it.
        Services.UpdateService.WaitForPreviousAfterUpdate(args);

        var mainInstance = AppInstance.FindOrRegisterForKey("Haul.Main");
        if (!mainInstance.IsCurrent)
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            // Redirect on a worker thread; the STA wait below keeps pumping COM messages meanwhile.
            Task.Run(() => mainInstance.RedirectActivationToAsync(activation).AsTask().Wait()).Wait();
            return 0;
        }

        mainInstance.Activated += OnActivatedByAnotherLaunch;

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });

        return 0;
    }

    private static void OnActivatedByAnotherLaunch(object? sender, AppActivationArguments args)
    {
        var commandLine = args.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch ? launch.Arguments : "";
        var window = App.MainWindow;
        window?.DispatcherQueue.TryEnqueue(() =>
        {
            window.BringToFront();
            if (!string.IsNullOrWhiteSpace(commandLine))
            {
                window.AddArguments(Haul.Core.Util.CommandLine.Split(commandLine));
            }
        });
    }
}
