using Haul.Core.Downloads;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Haul.Services;

/// <summary>Windows toast notifications for finished and failed downloads.</summary>
public static class NotificationService
{
    private static bool _registered;

    public static void Initialize()
    {
        try
        {
            AppNotificationManager.Default.NotificationInvoked += OnInvoked;
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception)
        {
            // Notifications are a nicety; the app works without them.
        }

        AppServices.Downloads.Completed += (_, item) =>
        {
            if (AppServices.Settings.Current.NotifyOnComplete)
            {
                Show(new AppNotificationBuilder()
                    .AddArgument("path", item.FullPath)
                    .AddText("Download complete")
                    .AddText(item.FileName)
                    .AddButton(new AppNotificationButton("Open").AddArgument("action", "open").AddArgument("path", item.FullPath))
                    .AddButton(new AppNotificationButton("Show in folder").AddArgument("action", "folder").AddArgument("path", item.FullPath)));
            }
        };

        AppServices.Downloads.Failed += (_, item) =>
        {
            if (AppServices.Settings.Current.NotifyOnComplete)
            {
                Show(new AppNotificationBuilder()
                    .AddText("Download failed")
                    .AddText(item.FileName)
                    .AddText(item.Error ?? ""));
            }
        };


        AppServices.Downloads.Extracted += (_, item) =>
        {
            if (AppServices.Settings.Current.NotifyOnComplete && item.ExtractedTo is { } output)
            {
                Show(new AppNotificationBuilder()
                    .AddArgument("path", output)
                    .AddText("Extracted")
                    .AddText(Path.GetFileName(output))
                    .AddButton(new AppNotificationButton("Open").AddArgument("action", "open").AddArgument("path", output))
                    .AddButton(new AppNotificationButton("Show in folder").AddArgument("action", "folder").AddArgument("path", output)));
            }
        };

        // A password prompt is worth a notification even when finished downloads are not.
        AppServices.Downloads.ChecksumFailed += (_, item) =>
        {
            Show(new AppNotificationBuilder()
                .AddArgument("path", item.FullPath)
                .AddText("Damaged download")
                .AddText(item.FileName)
                .AddText((item.VerifyMessage ?? "") + " Right-click it in Haul and choose Download again."));
        };

        AppServices.Scripts.ScriptFailed += (_, message) =>
            Show(new AppNotificationBuilder()
                .AddText("Couldn't run a script")
                .AddText(message)
                .AddText("Check the script in Settings > Event scripts."));

        AppServices.Downloads.Converted += (_, item) =>
        {
            var output = item.ConvertedTo ?? item.FullPath;
            if (AppServices.Settings.Current.NotifyOnComplete)
            {
                Show(new AppNotificationBuilder()
                    .AddArgument("path", output)
                    .AddText("Converted")
                    .AddText(Path.GetFileName(output))
                    .AddButton(new AppNotificationButton("Open").AddArgument("action", "open").AddArgument("path", output))
                    .AddButton(new AppNotificationButton("Show in folder").AddArgument("action", "folder").AddArgument("path", output)));
            }
        };

        AppServices.Downloads.ConversionFailed += (_, item) =>
        {
            if (AppServices.Settings.Current.NotifyOnComplete)
            {
                Show(new AppNotificationBuilder()
                    .AddArgument("path", item.FullPath)
                    .AddText("Couldn't convert")
                    .AddText(item.FileName)
                    .AddText(item.ConvertMessage ?? ""));
            }
        };

        AppServices.Downloads.ExtractionFailed += (_, item) =>
        {
            var needsPassword = item.Extraction == ExtractState.NeedsPassword;
            if (needsPassword || AppServices.Settings.Current.NotifyOnComplete)
            {
                Show(new AppNotificationBuilder()
                    .AddArgument("path", item.FullPath)
                    .AddText(needsPassword ? "Password needed" : "Couldn't extract")
                    .AddText(item.FileName)
                    .AddText(needsPassword ? "Right-click it in Haul and choose Enter password." : item.ExtractMessage ?? ""));
            }
        };
    }

    /// <summary>Shows an informational notification regardless of the download notification setting.</summary>
    public static void ShowInfo(string title, string text) =>
        Show(new AppNotificationBuilder().AddText(title).AddText(text));

    public static void Shutdown()
    {
        if (_registered)
        {
            try
            {
                AppNotificationManager.Default.Unregister();
            }
            catch (Exception)
            {
            }
        }
    }

    private static void Show(AppNotificationBuilder builder)
    {
        if (!_registered)
        {
            return;
        }

        try
        {
            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch (Exception)
        {
        }
    }

    private static void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        args.Arguments.TryGetValue("path", out var path);
        args.Arguments.TryGetValue("action", out var action);
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (action == "open")
        {
            ShellService.OpenFile(path);
        }
        else if (action == "folder")
        {
            ShellService.ShowInFolder(path);
        }
        else
        {
            App.MainWindow?.DispatcherQueue.TryEnqueue(() => App.MainWindow.BringToFront());
        }
    }
}
