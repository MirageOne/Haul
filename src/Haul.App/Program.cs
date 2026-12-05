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
        // Started by a browser for the Haul extension: pass its messages to the running Haul, nothing else.
        if (Haul.Core.Browser.NativeHost.IsBrowserLaunch(args))
        {
            return RunNativeHost();
        }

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

    private static int RunNativeHost()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            Haul.Core.Browser.NativeHost.RunAsync(input, output,
                (launch, token) => Haul.Core.Browser.BridgePipe.ConnectAsync(Haul.Core.Browser.BridgePipe.Name, launch ? StartHaul : null, token),
                CancellationToken.None).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception)
        {
            return 1; // the browser tells the extension the host went away
        }
    }

    /// <summary>
    /// Starts Haul for links from the extension. Through Explorer, so it isn't tied to this helper, which the
    /// browser may end (with everything it started) as soon as the answer is in.
    /// </summary>
    private static void StartHaul()
    {
        if (Environment.ProcessPath is { } exe)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { exe }, UseShellExecute = false })?.Dispose();
        }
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
