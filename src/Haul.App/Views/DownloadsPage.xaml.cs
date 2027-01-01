using Haul.Core.Downloads;
using Haul.Core.Video;
using Haul.Services;
using Haul.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace Haul.Views;

public sealed partial class DownloadsPage : Page
{
    internal static readonly (string Label, int KBps)[] SpeedPresets =
    [
        ("Unlimited", 0),
        ("500 KB/s", 500),
        ("1 MB/s", 1024),
        ("2 MB/s", 2048),
        ("5 MB/s", 5120),
        ("10 MB/s", 10240),
        ("25 MB/s", 25600),
    ];

    public DownloadsPage()
    {
        InitializeComponent();
        BuildSpeedMenu();
        AppServices.Settings.Changed += (_, _) => DispatcherQueue.TryEnqueue(UpdateSpeedButton);
    }

    public DownloadsViewModel ViewModel => App.MainWindow!.Downloads;

    private static DownloadManager Manager => AppServices.Downloads;

    /// <summary>The downloads the selection (or the clicked row) stands for; a package stands for all of its downloads.</summary>
    private List<DownloadItem> Selected(object? clicked = null)
    {
        var selected = List.SelectedItems.ToList();
        if (clicked is not null && !selected.Contains(clicked))
        {
            selected = [clicked];
        }

        return [.. selected
            .SelectMany(row => row switch
            {
                PackageViewModel package => package.Items,
                DownloadItemViewModel download => new[] { download.Item },
                _ => Array.Empty<DownloadItem>(),
            })
            .Distinct()];
    }

    private static PackageViewModel Package(object sender) => (PackageViewModel)((FrameworkElement)sender).Tag;

    private void OnTogglePackage(object sender, RoutedEventArgs e) => ViewModel.Toggle(Package(sender));

    private void OnPackagePause(object sender, RoutedEventArgs e) => Package(sender).Items.ToList().ForEach(Manager.Pause);

    private void OnPackageResume(object sender, RoutedEventArgs e) => Package(sender).Items.ToList().ForEach(Manager.Start);

    private void OnPackageFolder(object sender, RoutedEventArgs e) => ShellService.OpenFile(Package(sender).Directory);

    /// <summary>Fills the "When downloads finish" choices, with the current one checked.</summary>
    private void OnMoreMenuOpening(object sender, object e)
    {
        FinishMenu.Items.Clear();
        foreach (var action in FinishActions.Available)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = FinishActions.Label(action),
                GroupName = "finish",
                IsChecked = action == FinishActions.Current,
            };
            item.Click += (_, _) =>
            {
                FinishActions.Set(action);
                if (action != FinishAction.None && !Manager.IsBusy)
                {
                    App.MainWindow!.ShowToast("Nothing is downloading", $"Haul will {FinishActions.Label(action).ToLowerInvariant()} after the next downloads finish.");
                }
            };
            FinishMenu.Items.Add(item);
        }
    }

    private void OnStartAnyway(object sender, RoutedEventArgs e) => SchedulerService.StartAnyway();

    private void OnExpandAll(object sender, RoutedEventArgs e) => ViewModel.SetAllExpanded(true);

    private void OnCollapseAll(object sender, RoutedEventArgs e) => ViewModel.SetAllExpanded(false);

    private async Task RenamePackageAsync(PackageViewModel package)
    {
        var box = new TextBox { Header = "Name", Text = package.Name, MinWidth = 340 };
        box.SelectAll();
        var dialog = new ContentDialog
        {
            Title = "Rename package",
            Content = box,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.Text.Trim().Length > 0;

        if (await DialogService.ShowAsync(dialog, this) == ContentDialogResult.Primary)
        {
            Manager.SetPackage(package.Items, box.Text);
        }
    }

    /// <summary>Moves downloads into an existing package or a new one.</summary>
    private async Task MoveToPackageAsync(List<DownloadItem> items)
    {
        var names = ViewModel.Packages.Select(p => p.Name)
            .Concat(items.Select(i => i.Package))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var box = new ComboBox
        {
            Header = "Package",
            IsEditable = true,
            ItemsSource = names,
            PlaceholderText = "Pick one, or type a new name",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 340,
            Text = items.Select(i => i.Package).Distinct().Count() == 1 ? items[0].Package : "",
        };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(box);
        panel.Children.Add(new TextBlock
        {
            Text = "Leave it empty to take the downloads out of their package.",
            Style = (Style)Application.Current.Resources["CaptionStyle"],
            TextWrapping = TextWrapping.Wrap,
        });

        var dialog = new ContentDialog
        {
            Title = items.Count == 1 ? "Move to package" : $"Move {items.Count} downloads to package",
            Content = panel,
            PrimaryButtonText = "Move",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await DialogService.ShowAsync(dialog, this) == ContentDialogResult.Primary)
        {
            var name = box.SelectedItem as string ?? box.Text ?? "";
            if (string.IsNullOrWhiteSpace(name))
            {
                // Out of the package: each download stands on its own again.
                foreach (var item in items)
                {
                    Manager.SetPackage([item], "");
                }
            }
            else
            {
                Manager.SetPackage(items, name);
            }
        }
    }

    /// <summary>Moves downloads (and their files) to a folder the user picks.</summary>
    private async Task ChangeFolderAsync(List<DownloadItem> items)
    {
        var picker = new FolderPicker(App.MainWindow!.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null)
        {
            return;
        }

        var problems = await Manager.MoveAsync(items, folder.Path);
        if (problems.Count > 0)
        {
            App.MainWindow.ShowError(
                problems.Count == 1 ? "One download could not be moved" : $"{problems.Count} downloads could not be moved",
                string.Join(Environment.NewLine, problems));
        }
        else
        {
            App.MainWindow.ShowToast("Moved", items.Count == 1 ? $"{items[0].FileName} is now in {folder.Path}." : $"{items.Count} downloads are now in {folder.Path}.");
        }
    }

    private void BuildSpeedMenu()
    {
        foreach (var (label, kbps) in SpeedPresets)
        {
            var item = new RadioMenuFlyoutItem { Text = label, GroupName = "speed", Tag = kbps };
            item.Click += (_, _) => AppServices.Settings.Update(s => s.SpeedLimitKBps = kbps);
            SpeedMenu.Items.Add(item);
        }
        UpdateSpeedButton();
    }

    private void UpdateSpeedButton()
    {
        var current = AppServices.Settings.Current.SpeedLimitKBps;
        foreach (var item in SpeedMenu.Items.OfType<RadioMenuFlyoutItem>())
        {
            item.IsChecked = (int)item.Tag == current;
        }

        SpeedButtonText.Text = current == 0 ? "Unlimited"
            : SpeedPresets.FirstOrDefault(p => p.KBps == current).Label ?? $"{current} KB/s";
    }

    private void OnFilterChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem?.Tag is string tag && Enum.TryParse<DownloadFilter>(tag, out var filter))
        {
            ViewModel.Filter = filter;
        }
    }

    private void OnAddLinks(object sender, RoutedEventArgs e) => App.MainWindow!.ShowGrabber();

    private void OnResumeAll(object sender, RoutedEventArgs e) => Manager.StartAll();

    private void OnPauseAll(object sender, RoutedEventArgs e) => Manager.PauseAll();

    private void OnClearFinished(object sender, RoutedEventArgs e) => Manager.ClearCompleted();

    private void OnRetryFailed(object sender, RoutedEventArgs e)
    {
        foreach (var item in Manager.Items.Where(i => i.Status == DownloadStatus.Failed))
        {
            Manager.Start(item);
        }
    }

    private void OnOpenDownloadFolder(object sender, RoutedEventArgs e)
    {
        var dir = AppServices.Settings.Current.DownloadDirectory;
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
    }

    private void OnRowPause(object sender, RoutedEventArgs e) => Manager.Pause(((DownloadItemViewModel)((FrameworkElement)sender).Tag).Item);

    private void OnRowResume(object sender, RoutedEventArgs e) => Manager.Start(((DownloadItemViewModel)((FrameworkElement)sender).Tag).Item);

    private void OnRowOpen(object sender, RoutedEventArgs e) => ShellService.OpenFile(((DownloadItemViewModel)((FrameworkElement)sender).Tag).OpenPath);

    private void OnRowPassword(object sender, RoutedEventArgs e) => _ = AskPasswordAsync(((DownloadItemViewModel)((FrameworkElement)sender).Tag).Item);

    /// <summary>Connections, a speed limit and extraction for these downloads alone.</summary>
    private async Task DownloadSettingsAsync(List<DownloadItem> items)
    {
        var settings = AppServices.Settings.Current;
        var first = items[0];

        var connections = new ComboBox { Header = "Connections", MinWidth = 220 };
        connections.Items.Add($"As in Settings ({settings.ConnectionsPerDownload})");
        var counts = new List<int> { 1, 2, 4, 8, 16, 32 };
        if (first.MaxConnections is { } own && !counts.Contains(own))
        {
            counts.Add(own);
            counts.Sort();
        }
        counts.ForEach(c => connections.Items.Add(c.ToString()));
        connections.SelectedIndex = first.MaxConnections is { } chosen ? counts.IndexOf(chosen) + 1 : 0;

        var speed = new NumberBox
        {
            Header = "Speed limit (KB/s)",
            PlaceholderText = "No limit of its own",
            Minimum = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            SmallChange = 100,
            LargeChange = 1000,
            Value = first.SpeedLimitKBps ?? double.NaN,
            Description = settings.SpeedLimitKBps > 0
                ? $"The overall limit of {settings.SpeedLimitKBps} KB/s still applies to everything."
                : "Leave it empty to download as fast as the overall settings allow.",
        };

        var panel = new StackPanel { Spacing = 16, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = items.Count == 1 ? first.FileName : $"These settings apply to all {items.Count} downloads.",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionStyle"],
        });
        panel.Children.Add(connections);
        panel.Children.Add(speed);

        ComboBox? extract = null;
        if (items.Any(DownloadManager.IsArchive))
        {
            extract = new ComboBox { Header = "Extract when finished", MinWidth = 220 };
            extract.Items.Add($"As in Settings ({(settings.ExtractArchives ? "extract" : "don't extract")})");
            extract.Items.Add("Extract");
            extract.Items.Add("Don't extract");
            extract.SelectedIndex = first.Extract switch { true => 1, false => 2, null => 0 };
            panel.Children.Add(extract);
        }

        var dialog = new ContentDialog
        {
            Title = "Download settings",
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await DialogService.ShowAsync(dialog, this) != ContentDialogResult.Primary)
        {
            return;
        }

        int? connectionCount = connections.SelectedIndex > 0 ? counts[connections.SelectedIndex - 1] : null;
        int? speedLimit = double.IsNaN(speed.Value) || speed.Value <= 0 ? null : (int)Math.Round(speed.Value);
        bool? extractChoice = extract?.SelectedIndex switch { 1 => true, 2 => false, _ => null };
        if (extract is null)
        {
            extractChoice = first.Extract; // not shown: keep what they had
        }
        Manager.SetDownloadSettings(items, connectionCount, speedLimit, extractChoice);
    }

    /// <summary>Asks for a fresh address when a download's link has expired, and carries on from it.</summary>
    private async Task ChangeAddressAsync(DownloadItem item)
    {
        var box = new TextBox { Header = "New address", PlaceholderText = "https://…", TextWrapping = TextWrapping.Wrap };
        var problem = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
        };
        var checking = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = $"When the link of {item.FileName} has expired, get a new one from the site and paste it here. " +
                "Haul checks that it's the same file and carries on from what it already has.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(box);
        panel.Children.Add(checking);
        panel.Children.Add(problem);

        var dialog = new ContentDialog
        {
            Title = "New address",
            Content = panel,
            PrimaryButtonText = "Continue download",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        Uri? Address() => Haul.Core.Links.LinkExtractor.Extract(box.Text) is [var only] ? only : null;
        box.TextChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = Address() is not null;
            problem.Visibility = Visibility.Collapsed;
        };

        using var closed = new CancellationTokenSource();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            // Stays open while it's checked, so a wrong address can be corrected.
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            checking.Visibility = Visibility.Visible;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                if (Address() is { } address && await Manager.ChangeAddressAsync(item, address, timeout.Token) is { } reason)
                {
                    args.Cancel = true;
                    problem.Text = reason;
                    problem.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                checking.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };
        await DialogService.ShowAsync(dialog, this);
        await closed.CancelAsync();
    }

    /// <summary>Asks for other links to the same file, used when the current one fails.</summary>
    private async Task AddMirrorsAsync(DownloadItem item)
    {
        var box = new TextBox
        {
            Header = "Links",
            PlaceholderText = "One or more links to the same file on other sites",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 96,
        };
        var panel = new StackPanel { Spacing = 12, MinWidth = 400 };
        panel.Children.Add(new TextBlock
        {
            Text = $"If {item.FileName} can't be downloaded from {new Uri(item.Url).Host}, Haul carries on from one of these. " +
                "What's already downloaded is kept when the other site has the same file.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(box);
        if (item.Mirrors.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Already has: " + string.Join(", ", item.Mirrors.Select(m => new Uri(m).Host)),
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["CaptionStyle"],
            });
        }

        var dialog = new ContentDialog
        {
            Title = "Add mirror",
            Content = panel,
            PrimaryButtonText = "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = Haul.Core.Links.LinkExtractor.Extract(box.Text).Count > 0;

        if (await DialogService.ShowAsync(dialog, this) != ContentDialogResult.Primary)
        {
            return;
        }

        var added = Manager.AddMirrors(item, Haul.Core.Links.LinkExtractor.Extract(box.Text).Select(u => u.AbsoluteUri));
        App.MainWindow!.ShowToast(
            added == 0 ? "No new mirrors" : $"Added {added} mirror{(added == 1 ? "" : "s")}",
            item.Status == DownloadStatus.Failed && added > 0 ? "Resume the download to try them." : "",
            added == 0 ? InfoBarSeverity.Informational : InfoBarSeverity.Success);
    }

    /// <summary>Sets the password the downloads' archives are extracted with.</summary>
    private async Task SetPasswordAsync(List<DownloadItem> items)
    {
        var box = new TextBox
        {
            Header = "Password",
            PlaceholderText = "Leave empty for none",
            Text = items.Select(i => i.Password).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "",
        };
        var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = items.Count == 1
                ? $"{items[0].FileName} is extracted with this password."
                : $"These {items.Count} downloads are extracted with this password.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(box);

        var dialog = new ContentDialog
        {
            Title = "Archive password",
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };

        if (await DialogService.ShowAsync(dialog, this) == ContentDialogResult.Primary)
        {
            Manager.SetPassword(items, box.Text.Trim());
        }
    }

    /// <summary>Asks for an archive's password and extracts it with that.</summary>
    private async Task AskPasswordAsync(DownloadItem item)
    {
        var box = new PasswordBox { Header = "Password", PlaceholderText = "Archive password" };
        var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = $"{item.FileName} is protected with a password. The site you downloaded it from usually gives it next to the link.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(box);
        panel.Children.Add(new TextBlock
        {
            Text = "Passwords that work are remembered (encrypted for your Windows account) and tried on later archives. Manage them in Settings.",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionStyle"],
        });

        var dialog = new ContentDialog
        {
            Title = "Enter the archive password",
            Content = panel,
            PrimaryButtonText = "Extract",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        box.PasswordChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.Password.Length > 0;

        if (await DialogService.ShowAsync(dialog, this) == ContentDialogResult.Primary)
        {
            Manager.Extract(item, box.Password);
        }
    }

    private void OnRowFolder(object sender, RoutedEventArgs e) => ShellService.ShowInFolder(((DownloadItemViewModel)((FrameworkElement)sender).Tag).Item.FullPath);

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is PackageViewModel package)
        {
            ViewModel.Toggle(package);
            return;
        }

        if ((e.OriginalSource as FrameworkElement)?.DataContext is DownloadItemViewModel row)
        {
            if (row.NeedsPassword)
            {
                _ = AskPasswordAsync(row.Item);
            }
            else if (row.IsCompleted)
            {
                ShellService.OpenFile(row.OpenPath);
            }
            else if (row.CanResume)
            {
                Manager.Start(row.Item);
            }
        }
    }

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var row = (args.OriginalSource as FrameworkElement)?.DataContext;
        var items = Selected(row);
        if (items.Count == 0)
        {
            return;
        }

        args.Handled = true;
        var menu = new MenuFlyout();
        var single = items.Count == 1 ? items[0] : null;

        // A package header (alone) gets the package's own actions first.
        var selectedRows = List.SelectedItems.Contains(row!) ? List.SelectedItems.ToList() : [row!];
        if (selectedRows is [PackageViewModel package])
        {
            Add(menu, "Rename package…", "\uE8AC", () => _ = RenamePackageAsync(package));
            Add(menu, "Open folder", "\uE838", () => ShellService.OpenFile(package.Directory));
            var archives = package.Items
                .Where(i => i.Status == DownloadStatus.Completed && DownloadManager.IsArchive(i) && File.Exists(i.FullPath)
                    && i.Extraction is ExtractState.None or ExtractState.Failed)
                .ToList();
            if (archives.Count > 0)
            {
                Add(menu, "Extract", "\uE7B8", () => archives.ForEach(i => Manager.Extract(i)));
            }
            Add(menu, package.IsExpanded ? "Collapse" : "Expand", package.IsExpanded ? "\uE70E" : "\uE70D", () => ViewModel.Toggle(package));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var archive = single is { Status: DownloadStatus.Completed } && DownloadManager.IsArchive(single) ? single : null;
        if (archive?.Extraction == ExtractState.NeedsPassword)
        {
            Add(menu, "Enter password…", "\uE8D7", () => _ = AskPasswordAsync(archive));
        }

        if (single?.Status == DownloadStatus.Completed && File.Exists(single.FullPath))
        {
            Add(menu, "Open", "", () => ShellService.OpenFile(single.FullPath));
        }
        if (archive is { Extraction: ExtractState.Extracted, ExtractedTo: { } output } && Path.Exists(output))
        {
            Add(menu, "Open extracted", "", () => ShellService.OpenFile(output));
        }
        if (single is { Conversion: ConvertState.Converted, ConvertedTo: { } converted } && converted != single.FullPath && File.Exists(converted))
        {
            Add(menu, "Open converted", "\uE8E5", () => ShellService.OpenFile(converted));
        }
        if (single is not null)
        {
            Add(menu, "Show in folder", "", () => ShellService.ShowInFolder(
                File.Exists(single.FullPath) || single.ExtractedTo is not { } extracted ? single.FullPath : extracted));
        }
        if (archive is not null && archive.Extraction is not (ExtractState.Extracting or ExtractState.NeedsPassword) && File.Exists(archive.FullPath))
        {
            Add(menu, archive.Extraction == ExtractState.Extracted ? "Extract again" : "Extract", "\uE7B8", () => Manager.Extract(archive));
        }
        var extracting = items.Where(i => i.Status == DownloadStatus.Completed && i.Extraction == ExtractState.Extracting).ToList();
        if (extracting.Count > 0)
        {
            Add(menu, "Stop extracting", "\uE71A", () => extracting.ForEach(Manager.StopExtracting));
        }
        AddConvert(menu, items);
        var damaged = items.Where(i => i.Verification == VerifyState.Failed && !i.IsActive).ToList();
        if (damaged.Count > 0)
        {
            Add(menu, "Download again", "", () => damaged.ForEach(Manager.DownloadAgain));
        }
        var checkable = items.Where(i => i.Status == DownloadStatus.Completed && i.Verification != VerifyState.Checking
            && File.Exists(i.FullPath) && Manager.HasChecksum(i)).ToList();
        if (checkable.Count > 0)
        {
            Add(menu, checkable.Count == 1 ? "Check file" : "Check files", "", () => checkable.ForEach(i => Manager.CheckAgain(i)));
        }
        // A file that failed its checksum would only fail again on resume: it needs Download again.
        if (items.Any(i => i.Status is DownloadStatus.Paused || (i.Status == DownloadStatus.Failed && i.Verification != VerifyState.Failed)))
        {
            Add(menu, "Resume", "", () => items.ForEach(Manager.Start));
        }
        if (items.Any(i => i.IsActive || i.Status == DownloadStatus.Queued))
        {
            Add(menu, "Pause", "", () => items.ForEach(Manager.Pause));
        }
        if (items.Any(i => !i.IsFinished))
        {
            Add(menu, "Download next", "", () => Manager.Prioritize(items));
        }

        Add(menu, items.Count == 1 ? "Copy link" : "Copy links", "", () =>
        {
            var text = string.Join(Environment.NewLine, items.Select(i => i.Url));
            App.MainWindow!.Clipboard.Ignore(text);
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        });

        if (single is not null && single.Status != DownloadStatus.Completed)
        {
            Add(menu, "Add mirror…", "\uE71B", () => _ = AddMirrorsAsync(single));
        }
        if (single is { Status: not DownloadStatus.Completed, Handler: null })
        {
            Add(menu, "New address…", "\uE72C", () => _ = ChangeAddressAsync(single));
            if (Haul.Core.Archives.RemoteZip.CanPreview(single.FileName))
            {
                Add(menu, "Look inside…", "\uE7B8", () => _ = ZipPreview.ShowAsync(this, single.FileName, token => Manager.ListZipAsync(single, token)));
            }
        }
        if (single is { Status: DownloadStatus.Failed, Handler: null }
            && Uri.TryCreate(single.Referrer ?? single.Url, UriKind.Absolute, out var page))
        {
            // The site may want a person on the page again: a fresh robot check, a new Download button.
            Add(menu, "Open in Haul's browser", "\uE774", () => BrowserWindow.Open(page));
        }
        Add(menu, "Move to package…", "\uE8F1", () => _ = MoveToPackageAsync(items));
        if (items.Any(DownloadManager.IsArchive))
        {
            Add(menu, "Archive password…", "\uE8D7", () => _ = SetPasswordAsync(items));
        }
        Add(menu, "Change folder…", "\uE8DE", () => _ = ChangeFolderAsync(items));
        Add(menu, "Download settings…", "\uE713", () => _ = DownloadSettingsAsync(items));

        menu.Items.Add(new MenuFlyoutSeparator());
        Add(menu, "Remove from list", "", () => _ = Manager.RemoveAsync(items, deleteFiles: false));
        if (items.Any(i => i.Status == DownloadStatus.Completed))
        {
            Add(menu, items.Count(i => i.Status == DownloadStatus.Completed) == 1 ? "Delete file" : "Delete files", "", () => _ = ConfirmDeleteAsync(items));
        }

        if (args.TryGetPosition(sender, out var point))
        {
            menu.ShowAt(sender, point);
        }
        else
        {
            menu.ShowAt(sender as FrameworkElement);
        }
    }

    /// <summary>"Convert" with what the selected videos or songs can become, and "Stop converting".</summary>
    private void AddConvert(MenuFlyout menu, IReadOnlyList<DownloadItem> items)
    {
        var converting = items.Where(i => i.Status == DownloadStatus.Completed && i.Conversion == ConvertState.Converting).ToList();
        if (converting.Count > 0)
        {
            Add(menu, "Stop converting", "", () => converting.ForEach(Manager.StopConverting));
        }

        var media = items.Where(i => i.Status == DownloadStatus.Completed && i.Conversion != ConvertState.Converting
            && Converter.IsMedia(i.FileName) && File.Exists(i.FullPath)).ToList();
        if (media.Count == 0)
        {
            return;
        }

        var sub = new MenuFlyoutSubItem { Text = "Convert", Icon = new FontIcon { Glyph = "" } };
        if (Manager.Converter is not { IsAvailable: true })
        {
            sub.Items.Add(new MenuFlyoutItem { Text = "Needs FFmpeg: get it in Settings > Video sites", IsEnabled = false });
        }
        else
        {
            // What all of them can become (a song can't become a video).
            var kinds = media.Select(i => Converter.KindsFor(i.FileName)).Aggregate((a, b) => [.. a.Intersect(b)]);
            foreach (var kind in kinds)
            {
                var item = new MenuFlyoutItem { Text = Converter.Describe(kind) };
                item.Click += (_, _) => media.ForEach(i => Manager.Convert(i, kind));
                sub.Items.Add(item);
            }
        }
        menu.Items.Add(sub);
    }

    private static void Add(MenuFlyout menu, string text, string glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private async Task ConfirmDeleteAsync(List<DownloadItem> items)
    {
        var files = items.Count(i => i.Status == DownloadStatus.Completed);
        var dialog = new ContentDialog
        {
            Title = files == 1 ? "Delete this file?" : $"Delete {files} files?",
            Content = "The files go to the Recycle Bin and the downloads are removed from the list.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await DialogService.ShowAsync(dialog, this) == ContentDialogResult.Primary)
        {
            await Manager.RemoveAsync(items, deleteFiles: false);
            foreach (var item in items.Where(i => i.Status == DownloadStatus.Completed && File.Exists(i.FullPath)))
            {
                try
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(item.FullPath,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                }
            }
        }
    }

    private void OnDeleteAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox)
        {
            return;
        }

        var items = Selected();
        if (items.Count > 0)
        {
            args.Handled = true;
            _ = Manager.RemoveAsync(items, deleteFiles: false);
        }
    }

    private void OnSelectAllAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox)
        {
            return;
        }

        args.Handled = true;
        List.SelectAll();
    }

    private void OnDragOver(object sender, DragEventArgs e) => MainWindow.CanDrop(e);

    private async void OnDrop(object sender, DragEventArgs e) => await App.MainWindow!.AddDroppedAsync(e.DataView);
}
