using System.ComponentModel;
using Haul.Core.Links;
using Haul.Core.Settings;
using Haul.Services;
using Haul.ViewModels;
using Haul.Views;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace Haul;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };

    public MainWindow()
    {
        InitializeComponent();

        Title = "Haul";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        SizeAndCenter();

        Downloads = new DownloadsViewModel(DispatcherQueue);
        Grabber = new LinkGrabberViewModel(DispatcherQueue);
        Downloads.PropertyChanged += OnDownloadsChanged;
        Grabber.Rows.CollectionChanged += (_, _) => UpdateBadges();

        Clipboard = new ClipboardWatcher(text => DispatcherQueue.TryEnqueue(() =>
        {
            var added = AddLinks(text, navigate: false);
            if (added > 0)
            {
                ShowToast($"Found {added} link{(added == 1 ? "" : "s")} on the clipboard", "Open the link grabber to start them.");
            }
        }));

        ApplyTheme(AppServices.Settings.Current.Theme);
        AppServices.Settings.Changed += (_, _) => DispatcherQueue.TryEnqueue(() => ApplyTheme(AppServices.Settings.Current.Theme));
        RootGrid.ActualThemeChanged += (_, _) => UpdateCaptionButtons();

        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Toast.IsOpen = false;
        };

        UpdateService.Changed += (_, _) => DispatcherQueue.TryEnqueue(ShowUpdate);

        CreateTrayIcon();
        AppWindow.Closing += OnClosing;
        Closed += (_, _) =>
        {
            _tray?.Dispose();
            AppServices.Shutdown();
        };

        ContentFrame.Navigate(typeof(DownloadsPage));
        UpdateBadges();
    }

    private TrayIcon? _tray;
    private bool _exiting;

    /// <summary>Closes the window and ends the app, even when closing normally hides it to the tray.</summary>
    private bool _updateDismissed;

    /// <summary>The "new version" banner, kept in step with the update service.</summary>
    private void ShowUpdate()
    {
        if (UpdateService.Available is not { } update || _updateDismissed)
        {
            UpdateBar.IsOpen = false;
            return;
        }

        UpdateBar.Title = $"Haul {update.Version.ToString(3)} is available";
        var progress = UpdateService.Progress;
        UpdateBar.Message = UpdateService.InstallError is { } error ? "Couldn't update: " + error
            : progress is { } p ? $"Downloading the update… {p:P0}"
            : UpdateService.CanInstall ? "Haul restarts into the new version." + (AppServices.Settings.Current.ResumeOnStartup ? " Downloads carry on where they were." : "")
            : "Get it from the release page.";
        UpdateBar.Severity = UpdateService.InstallError is null ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        UpdateNowButton.Content = UpdateService.CanInstall ? "Update now" : "Open the release page";
        UpdateNowButton.IsEnabled = progress is null;
        UpdateProgress.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateProgress.Value = progress ?? 0;
        UpdateBar.IsOpen = true;
    }

    private async void OnUpdateNow(object sender, RoutedEventArgs e)
    {
        if (UpdateService.Available is not { } update)
        {
            return;
        }
        if (!UpdateService.CanInstall)
        {
            OpenInBrowser(update.PageUrl);
            return;
        }
        if (await UpdateService.InstallAsync(update))
        {
            ExitApp(); // the new Haul is waiting for this one to close
        }
    }

    private void OnWhatsNew(object sender, RoutedEventArgs e) => OpenInBrowser(UpdateService.Available?.PageUrl ?? UpdateService.ReleasesPage);

    private void OnSkipUpdate(object sender, RoutedEventArgs e)
    {
        if (UpdateService.Available is { } update)
        {
            UpdateService.Skip(update);
        }
    }

    private void OnUpdateBarClosed(InfoBar sender, InfoBarClosedEventArgs args) => _updateDismissed = true; // until the next start

    private static void OpenInBrowser(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
    }

    public void ExitApp()
    {
        _exiting = true;
        Close();
    }

    private void CreateTrayIcon()
    {
        try
        {
            _tray = new TrayIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"), "Haul");
            _tray.Invoked += (_, _) => BringToFront();
            _tray.MenuProvider = BuildTrayMenu;
        }
        catch (Exception)
        {
            // Without a tray icon, closing the window simply exits.
            _tray = null;
        }
    }

    private IReadOnlyList<TrayIcon.MenuItem> BuildTrayMenu()
    {
        var items = AppServices.Downloads.Items;
        var canStart = items.Any(i => i.Status is Core.Downloads.DownloadStatus.Paused or Core.Downloads.DownloadStatus.Failed);
        var canPause = items.Any(i => i.IsActive || i.Status == Core.Downloads.DownloadStatus.Queued);
        var limit = AppServices.Settings.Current.SpeedLimitKBps;

        var speed = DownloadsPage.SpeedPresets
            .Select(p => new TrayIcon.MenuItem(p.Label, () => AppServices.Settings.Update(s => s.SpeedLimitKBps = p.KBps), IsChecked: p.KBps == limit))
            .ToList();

        return
        [
            new("Open Haul", BringToFront),
            new("Add links from clipboard", () => _ = PasteLinksAsync()),
            TrayIcon.MenuItem.Separator,
            .. (AppServices.Downloads.IsHeld
                ? new TrayIcon.MenuItem[] { new("Start now (on hold by schedule)", SchedulerService.StartAnyway) }
                : []),
            new("Start all", AppServices.Downloads.StartAll, IsEnabled: canStart),
            new("Pause all", AppServices.Downloads.PauseAll, IsEnabled: canPause),
            new("Speed limit", Children: speed),
            new("When downloads finish", Children: [.. FinishActions.Available.Select(a =>
                new TrayIcon.MenuItem(FinishActions.Label(a), () => FinishActions.Set(a), IsChecked: a == FinishActions.Current))]),
            TrayIcon.MenuItem.Separator,
            new("Exit Haul", ExitApp),
        ];
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exiting || _tray is null || !AppServices.Settings.Current.CloseToTray)
        {
            return;
        }

        // Keep downloading in the background; the tray icon brings the window back.
        args.Cancel = true;
        AppWindow.Hide();

        if (!AppServices.Settings.Current.TrayHintShown)
        {
            AppServices.Settings.Update(s => s.TrayHintShown = true);
            NotificationService.ShowInfo("Haul is still running",
                "Downloads continue in the background. Click the Haul icon in the notification area to open it, or right-click it to exit.");
        }
    }

    private bool _finishCountdown;

    /// <summary>
    /// Shows a one-minute countdown before carrying out what was chosen for when downloads finish, so it can
    /// still be cancelled. If new downloads start in the meantime, it waits for those.
    /// </summary>
    public async Task RunFinishActionAsync(FinishAction action)
    {
        if (_finishCountdown || action == FinishAction.None || AppServices.Downloads.IsBusy)
        {
            return;
        }

        _finishCountdown = true;
        try
        {
            BringToFront();

            // One dialog at a time: wait for any open one to close.
            while (DialogService.IsOpen)
            {
                await Task.Delay(500);
            }

            var verb = FinishActions.Label(action);
            var seconds = 60;
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
            void UpdateText() => text.Text = action == FinishAction.CloseHaul
                ? $"Haul closes in {seconds} seconds."
                : $"Your PC will {verb.ToLowerInvariant()} in {seconds} seconds. Save any open work first.";
            UpdateText();

            var dialog = new ContentDialog
            {
                Title = "Downloads finished",
                Content = text,
                PrimaryButtonText = verb + " now",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };

            var timeUp = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) =>
            {
                seconds--;
                UpdateText();
                if (seconds <= 0 || AppServices.Downloads.IsBusy)
                {
                    timeUp = seconds <= 0;
                    timer.Stop();
                    dialog.Hide();
                }
            };
            timer.Start();
            var result = await DialogService.ShowAsync(dialog, RootGrid);
            timer.Stop();

            if (AppServices.Downloads.IsBusy)
            {
                ShowToast("New downloads started", $"Haul will {verb.ToLowerInvariant()} when they finish.");
                return; // still armed
            }

            if (result != ContentDialogResult.Primary && !timeUp)
            {
                FinishActions.Set(FinishAction.None);
                ShowToast("Cancelled", "Nothing happens when downloads finish.");
                return;
            }

            FinishActions.Set(FinishAction.None);
            if (!FinishActions.Execute(action))
            {
                ShowError($"Couldn't {verb.ToLowerInvariant()}", "Windows did not allow it. Check your power settings or try it from the Start menu.");
            }
        }
        finally
        {
            _finishCountdown = false;
        }
    }

    public DownloadsViewModel Downloads { get; }

    public LinkGrabberViewModel Grabber { get; }

    public ClipboardWatcher Clipboard { get; }

    /// <summary>Adds links from text to the grabber. Returns how many were new.</summary>
    public int AddLinks(string text, bool navigate)
    {
        var added = Grabber.AddText(text);
        if (navigate)
        {
            SelectPage("grabber");
        }
        return added;
    }

    /// <summary>
    /// Adds what Haul was started with: link list files (Haul.exe links.txt, or Open with in Explorer) are read,
    /// everything else is taken as text holding links.
    /// </summary>
    public void AddArguments(IReadOnlyList<string> args)
    {
        var text = new List<string>();
        var files = new List<string>();
        foreach (var arg in args)
        {
            (LinkFiles.IsLinkFile(arg) && Path.IsPathFullyQualified(arg) && File.Exists(arg) ? files : text).Add(arg);
        }

        foreach (var path in files)
        {
            AddLinkFile(path);
        }
        if (text.Count > 0)
        {
            AddLinks(string.Join(Environment.NewLine, text), navigate: true);
        }
        else if (files.Count > 0)
        {
            SelectPage("grabber");
        }
    }

    /// <summary>Reads a link list file into the link grabber. Returns how many links were new.</summary>
    public int AddLinkFile(string path)
    {
        var name = Path.GetFileName(path);
        try
        {
            var added = LinkFiles.Read(path).Sum(job => Grabber.AddJob(job));
            ShowToast(added == 0 ? $"No new links in {name}" : $"Added {added} link{(added == 1 ? "" : "s")} from {name}", "");
            return added;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast($"Couldn't read {name}", ex.Message, InfoBarSeverity.Error);
            return 0;
        }
    }

    /// <summary>A link list turned up in the watched folder.</summary>
    public void AddWatchedFile(string name, IReadOnlyList<LinkJob> jobs, string? error)
    {
        string title, message;
        if (error is not null)
        {
            (title, message) = ($"Couldn't read {name}", error);
        }
        else
        {
            var autoStart = AppServices.Settings.Current.WatchFolderAutoStart;
            var added = jobs.Sum(job => Grabber.AddJob(job, autoStart));
            if (added == 0)
            {
                return; // nothing new: not worth a word
            }

            title = $"{added} link{(added == 1 ? "" : "s")} from {name}";
            message = jobs.All(j => j.AutoStart ?? autoStart)
                ? "They start downloading once they're checked."
                : "They're in the link grabber, ready to start.";
        }

        if (AppWindow.IsVisible)
        {
            ShowToast(title, message, error is null ? InfoBarSeverity.Informational : InfoBarSeverity.Error);
        }
        else
        {
            NotificationService.ShowInfo(title, message);
        }
    }

    /// <summary>Links from the browser extension or a Click'n'Load button.</summary>
    public void AddBrowserLinks(Haul.Core.Browser.LinkDrop drop)
    {
        var added = Grabber.AddJob(new LinkJob(drop.Text, drop.Package, drop.Password), drop.Start);
        if (added == 0)
        {
            return;
        }

        var title = $"{added} link{(added == 1 ? "" : "s")} from {drop.Source}";
        var message = drop.Start ? "They start downloading once they're checked." : "They're in the link grabber, ready to start.";
        if (AppWindow.IsVisible)
        {
            ShowToast(title, message);
        }
        else
        {
            NotificationService.ShowInfo(title, message);
        }
    }

    /// <summary>Asks whether a browser extension may send links. Null if it can't ask right now.</summary>
    public async Task<bool?> AskToPairAsync(string origin, string name)
    {
        BringToFront();
        if (DialogService.IsOpen)
        {
            return null;
        }

        var text = new StackPanel { Spacing = 8, MaxWidth = 440 };
        text.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"The Haul extension in {name} wants to send links to Haul. Allow it only if you just clicked Connect in your browser.",
        });
        text.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionStyle"],
            Text = origin,
            IsTextSelectionEnabled = true,
        });
        var dialog = new ContentDialog
        {
            Title = $"Connect {name}?",
            Content = text,
            PrimaryButtonText = "Allow",
            CloseButtonText = "Don't allow",
            DefaultButton = ContentDialogButton.Close,
        };
        return await DialogService.ShowAsync(dialog, RootGrid) == ContentDialogResult.Primary;
    }

    /// <summary>Links sent from the remote-control page: checked, then started.</summary>
    public void AddRemoteLinks(string text)
    {
        var added = Grabber.AddJob(new LinkJob(text), autoStart: true);
        if (added == 0)
        {
            return;
        }

        var title = $"{added} link{(added == 1 ? "" : "s")} from remote control";
        const string message = "They start downloading once they're checked.";
        if (AppWindow.IsVisible)
        {
            ShowToast(title, message);
        }
        else
        {
            NotificationService.ShowInfo(title, message);
        }
    }

    /// <summary>Adds what was dropped on the window: link list files, a link, or text with links.</summary>
    public async Task AddDroppedAsync(DataPackageView data)
    {
        if (data.Contains(StandardDataFormats.StorageItems))
        {
            var paths = (await data.GetStorageItemsAsync()).Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            var lists = paths.Where(LinkFiles.IsLinkFile).ToList();
            foreach (var path in lists)
            {
                AddLinkFile(path);
            }
            if (lists.Count > 0)
            {
                SelectPage("grabber");
            }
            else
            {
                ShowToast("Not a list of links", "Drop .txt, .crawljob, .url, .html or .meta4 files, or links.", InfoBarSeverity.Warning);
            }
        }
        else if (data.Contains(StandardDataFormats.WebLink))
        {
            AddLinks((await data.GetWebLinkAsync()).AbsoluteUri, navigate: true);
        }
        else if (data.Contains(StandardDataFormats.Text))
        {
            AddLinks(await data.GetTextAsync(), navigate: true);
        }
    }

    /// <summary>Whether a drag holds something <see cref="AddDroppedAsync"/> takes.</summary>
    public static bool CanDrop(DragEventArgs e)
    {
        var data = e.DataView;
        if (!data.Contains(StandardDataFormats.StorageItems) && !data.Contains(StandardDataFormats.Text) && !data.Contains(StandardDataFormats.WebLink))
        {
            return false;
        }

        e.AcceptedOperation = DataPackageOperation.Link | DataPackageOperation.Copy;
        e.DragUIOverride.Caption = data.Contains(StandardDataFormats.StorageItems) ? "Add links from file" : "Add links";
        return true;
    }

    public void ShowGrabber() => SelectPage("grabber");

    public void ShowDownloads() => SelectPage("downloads");

    public void ShowToast(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        Toast.Title = title;
        Toast.Message = message;
        Toast.Severity = severity;
        Toast.IsOpen = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void ShowError(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
        };
        _ = DialogService.ShowAsync(dialog, RootGrid);
    }

    public void BringToFront()
    {
        if (!AppWindow.IsVisible)
        {
            AppWindow.Show(true);
        }
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        Activate();
    }

    private void OnPasteAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // Let text boxes handle their own paste.
        if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox or AutoSuggestBox or NumberBox)
        {
            return;
        }

        args.Handled = true;
        _ = PasteLinksAsync();
    }

    /// <summary>Adds the links on the clipboard to the grabber and shows it.</summary>
    public async Task PasteLinksAsync()
    {
        BringToFront();
        try
        {
            var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.Text))
            {
                var text = await content.GetTextAsync();
                var added = AddLinks(text, navigate: true);
                if (added == 0)
                {
                    ShowToast("No new links", "The clipboard has no web links that are not already listed.");
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private void OnAddLinksAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        SelectPage("grabber");
    }

    private void OnDownloadsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadsViewModel.ActiveCount) or nameof(DownloadsViewModel.TotalSpeedText) or nameof(DownloadsViewModel.Summary))
        {
            UpdateBadges();
        }
    }

    private void UpdateBadges()
    {
        DownloadsBadge.Value = Downloads.ActiveCount;
        DownloadsBadge.Visibility = Downloads.ActiveCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        GrabberBadge.Value = Grabber.Rows.Count;
        GrabberBadge.Visibility = Grabber.Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        TitleSpeed.Text = string.IsNullOrEmpty(Downloads.TotalSpeedText) ? "" : "↓ " + Downloads.TotalSpeedText;
        Title = string.IsNullOrEmpty(Downloads.TotalSpeedText) ? "Haul" : $"Haul · {Downloads.TotalSpeedText}";

        _tray?.SetTooltip(string.IsNullOrEmpty(Downloads.TotalSpeedText)
            ? $"Haul\n{Downloads.Summary}"
            : $"Haul · ↓ {Downloads.TotalSpeedText}\n{Downloads.Summary}");
    }

    private void SelectPage(string tag)
    {
        var item = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == tag);
        if (item is not null)
        {
            NavView.SelectedItem = item;
        }
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var page = args.IsSettingsSelected
            ? typeof(SettingsPage)
            : (args.SelectedItem as NavigationViewItem)?.Tag switch
            {
                "grabber" => typeof(LinkGrabberPage),
                "plugins" => typeof(PluginsPage),
                "history" => typeof(HistoryPage),
                _ => typeof(DownloadsPage),
            };

        if (ContentFrame.CurrentSourcePageType != page)
        {
            ContentFrame.Navigate(page, null, args.RecommendedNavigationTransitionInfo);
        }
    }

    private void SizeAndCenter()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min(area.Width, Math.Max(1040, (int)(area.Width * 0.62)));
        var height = Math.Min(area.Height, Math.Max(680, (int)(area.Height * 0.68)));
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            area.X + ((area.Width - width) / 2), area.Y + ((area.Height - height) / 2), width, height));

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 480;
            presenter.PreferredMinimumHeight = 400;
        }
    }

    private void ApplyTheme(AppTheme theme)
    {
        RootGrid.RequestedTheme = theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        UpdateCaptionButtons();
    }

    /// <summary>Keeps the minimize / maximize / close glyphs readable in both themes.</summary>
    private void UpdateCaptionButtons()
    {
        var dark = RootGrid.ActualTheme == ElementTheme.Dark;
        var tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        tb.ButtonInactiveForegroundColor = dark ? Color.FromArgb(0xFF, 0x9A, 0x9A, 0x9A) : Color.FromArgb(0xFF, 0x80, 0x80, 0x80);
        tb.ButtonHoverBackgroundColor = dark ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x10, 0x00, 0x00, 0x00);
        tb.ButtonHoverForegroundColor = tb.ButtonForegroundColor;
        tb.ButtonPressedBackgroundColor = dark ? Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x08, 0x00, 0x00, 0x00);
        tb.ButtonPressedForegroundColor = tb.ButtonForegroundColor;
    }
}
