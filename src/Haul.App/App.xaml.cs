using Haul.Services;
using Microsoft.UI.Xaml;

namespace Haul;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            // Keep the app (and running downloads) alive and tell the user instead of vanishing.
            e.Handled = true;
            LogCrash(e.Exception);
            MainWindow?.ShowError("Something went wrong", e.Exception.Message);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash(e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>Appends to %LOCALAPPDATA%\Haul\crash.log so problems can be diagnosed later.</summary>
    private static void LogCrash(Exception? ex)
    {
        try
        {
            var path = Path.Combine(AppServices.DataDirectory, "crash.log");
            Directory.CreateDirectory(AppServices.DataDirectory);
            File.AppendAllText(path, $"[{DateTimeOffset.Now:u}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    public static MainWindow? MainWindow { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppServices.Initialize();
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToList();
        UpdateService.Initialize(arguments);

        MainWindow = new MainWindow();
        MainWindow.Activate();

        // Links or link lists passed on the command line, e.g. Haul.exe https://example.com/file.zip or Haul.exe links.txt
        MainWindow.AddArguments(UpdateService.WithoutMarker(arguments));
        if (UpdateService.JustUpdated)
        {
            MainWindow.ShowToast($"Haul was updated to {UpdateService.CurrentVersion.ToString(3)}",
                AppServices.Settings.Current.ResumeOnStartup ? "Downloads carry on where they were." : "");
        }

        Services.FolderWatchService.FileFound += (name, jobs, error) =>
            MainWindow.DispatcherQueue.TryEnqueue(() => MainWindow.AddWatchedFile(name, jobs, error));
        Services.FolderWatchService.Initialize();

        Services.RemoteService.Initialize(text =>
            MainWindow.DispatcherQueue.TryEnqueue(() => MainWindow.AddRemoteLinks(text)));

        Services.BrowserService.Initialize(
            drop => MainWindow.DispatcherQueue.TryEnqueue(() => MainWindow.AddBrowserLinks(drop)),
            (origin, name) =>
            {
                var answer = new TaskCompletionSource<bool?>();
                if (!MainWindow.DispatcherQueue.TryEnqueue(async () => answer.TrySetResult(await MainWindow.AskToPairAsync(origin, name))))
                {
                    answer.TrySetResult(null);
                }
                return answer.Task;
            });
    }
}
