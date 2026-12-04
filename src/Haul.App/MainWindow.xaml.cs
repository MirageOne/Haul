using System.ComponentModel;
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
