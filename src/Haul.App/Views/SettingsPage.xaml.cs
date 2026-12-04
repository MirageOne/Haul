using System.Diagnostics;
using System.Reflection;
using Haul.Core.Settings;
using Haul.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Windows.Storage.Pickers;

namespace Haul.Views;

public sealed partial class SettingsPage : Page
{
    private bool _loading;

    public SettingsPage()
    {
        InitializeComponent();
        Load();

        BuildPasswords();
        BuildRules();
        AppServices.Settings.Changed += OnSettingsChanged;
        Unloaded += (_, _) => AppServices.Settings.Changed -= OnSettingsChanged;
        AppServices.Passwords.Changed += OnPasswordsChanged;
        Unloaded += (_, _) => AppServices.Passwords.Changed -= OnPasswordsChanged;
    }

    private void OnPasswordsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(BuildPasswords);

    /// <summary>Keeps the page in step when something else changes settings (the schedule, the toolbar speed menu).</summary>
    private void OnSettingsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        _loading = true;
        SpeedBox.Value = AppServices.Settings.Current.SpeedLimitKBps;
        _loading = false;
        BuildRules();
    });

    private static string DescribeAction(ScheduleRule rule) => rule.Action switch
    {
        ScheduleAction.StartDownloads => "Start downloads",
        ScheduleAction.PauseDownloads => "Pause downloads",
        _ => rule.SpeedLimitKBps == 0 ? "Remove the speed limit" : $"Limit speed to {Core.Util.FileNames.FormatSpeed(rule.SpeedLimitKBps * 1024.0)}",
    };

    private void BuildRules()
    {
        RulesPanel.Children.Clear();
        var rules = AppServices.Settings.Current.Schedule.OrderBy(r => r.Time).ToList();
        if (rules.Count == 0)
        {
            RulesPanel.Children.Add(new TextBlock { Text = "No rules: downloads run whenever you start them.", Style = (Style)Application.Current.Resources["CaptionStyle"] });
            return;
        }

        foreach (var rule in rules)
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var toggle = new ToggleSwitch { IsOn = rule.Enabled, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(toggle, "Rule on");
            var id = rule.Id;
            toggle.Toggled += (_, _) => UpdateRule(id, r => r.Enabled = toggle.IsOn);
            grid.Children.Add(toggle);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Opacity = rule.Enabled ? 1 : 0.6 };
            text.Children.Add(new TextBlock { Text = Schedule.DescribeWhen(rule) });
            text.Children.Add(new TextBlock { Text = DescribeAction(rule), Style = (Style)Application.Current.Resources["CaptionStyle"] });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var edit = IconButton("\uE70F", "Edit rule");
            edit.Click += (_, _) => _ = EditRuleAsync(rule);
            Grid.SetColumn(edit, 2);
            grid.Children.Add(edit);

            var remove = IconButton("\uE711", "Remove rule");
            remove.Click += (_, _) => AppServices.Settings.Update(s => s.Schedule.RemoveAll(r => r.Id == id));
            Grid.SetColumn(remove, 3);
            grid.Children.Add(remove);

            RulesPanel.Children.Add(grid);
        }
    }

    private static Button IconButton(string glyph, string name)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 12 },
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Padding = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(button, name);
        AutomationProperties.SetName(button, name);
        return button;
    }

    private static void UpdateRule(Guid id, Action<ScheduleRule> change) => AppServices.Settings.Update(s =>
    {
        if (s.Schedule.FirstOrDefault(r => r.Id == id) is { } rule)
        {
            change(rule);
        }
    });

    private void OnAddRule(object sender, RoutedEventArgs e) => _ = EditRuleAsync(null);

    /// <summary>The add / edit rule dialog.</summary>
    private async Task EditRuleAsync(ScheduleRule? existing)
    {
        var rule = existing?.Clone() ?? new ScheduleRule { Time = new TimeOnly(1, 0), Action = ScheduleAction.StartDownloads };

        var time = new TimePicker { Header = "Time", Time = rule.Time.ToTimeSpan(), ClockIdentifier = "24HourClock", MinuteIncrement = 5 };

        var days = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var dayFlags = new[] { Weekdays.Monday, Weekdays.Tuesday, Weekdays.Wednesday, Weekdays.Thursday, Weekdays.Friday, Weekdays.Saturday, Weekdays.Sunday };
        var dayButtons = dayFlags.Select(d =>
        {
            var b = new ToggleButton { Content = d.ToString()[..3], IsChecked = rule.Days.HasFlag(d), MinWidth = 48, Padding = new Thickness(6, 5, 6, 6) };
            AutomationProperties.SetName(b, d.ToString());
            days.Children.Add(b);
            return (Flag: d, Button: b);
        }).ToList();
        var daysPanel = new StackPanel { Spacing = 6 };
        daysPanel.Children.Add(new TextBlock { Text = "Days" });
        daysPanel.Children.Add(days);

        var action = new ComboBox { Header = "Then", HorizontalAlignment = HorizontalAlignment.Stretch };
        action.Items.Add("Start downloads");
        action.Items.Add("Pause downloads");
        action.Items.Add("Set the speed limit");
        action.SelectedIndex = (int)rule.Action;

        var speed = new NumberBox
        {
            Header = "Speed limit in KB/s (0 = unlimited)",
            Minimum = 0,
            Maximum = 10_000_000,
            SmallChange = 256,
            LargeChange = 1024,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Value = rule.SpeedLimitKBps,
        };
        void ShowSpeed() => speed.Visibility = action.SelectedIndex == (int)ScheduleAction.SpeedLimit ? Visibility.Visible : Visibility.Collapsed;
        action.SelectionChanged += (_, _) => ShowSpeed();
        ShowSpeed();

        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], Visibility = Visibility.Collapsed };

        var panel = new StackPanel { Spacing = 16, MinWidth = 380 };
        panel.Children.Add(time);
        panel.Children.Add(daysPanel);
        panel.Children.Add(action);
        panel.Children.Add(speed);
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            Title = existing is null ? "Add schedule rule" : "Edit schedule rule",
            Content = panel,
            PrimaryButtonText = existing is null ? "Add" : "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var chosen = dayButtons.Where(d => d.Button.IsChecked == true).Aggregate(Weekdays.None, (all, d) => all | d.Flag);
            if (chosen == Weekdays.None)
            {
                error.Text = "Pick at least one day.";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };

        if (await DialogService.ShowAsync(dialog, this) != ContentDialogResult.Primary)
        {
            return;
        }

        rule.Time = TimeOnly.FromTimeSpan(time.Time);
        rule.Days = dayButtons.Where(d => d.Button.IsChecked == true).Aggregate(Weekdays.None, (all, d) => all | d.Flag);
        rule.Action = (ScheduleAction)action.SelectedIndex;
        rule.SpeedLimitKBps = double.IsNaN(speed.Value) ? 0 : (int)speed.Value;

        AppServices.Settings.Update(s =>
        {
            s.Schedule.RemoveAll(r => r.Id == rule.Id);
            s.Schedule.Add(rule);
        });
    }

    private void OnRevealPasswords(object sender, RoutedEventArgs e) => BuildPasswords();

    private void BuildPasswords()
    {
        PasswordsPanel.Children.Clear();
        var passwords = AppServices.Passwords.Passwords;
        if (passwords.Count == 0)
        {
            PasswordsPanel.Children.Add(new TextBlock
            {
                Text = "No saved passwords.",
                Style = (Style)Application.Current.Resources["CaptionStyle"],
            });
            return;
        }

        var reveal = RevealPasswords.IsChecked == true;
        foreach (var password in passwords)
        {
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            grid.Children.Add(new TextBlock
            {
                Text = reveal ? password : new string('•', Math.Clamp(password.Length, 6, 16)),
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
                IsTextSelectionEnabled = reveal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var remove = new Button
            {
                Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Padding = new Thickness(8),
            };
            ToolTipService.SetToolTip(remove, "Remove");
            remove.Click += (_, _) => AppServices.Passwords.Remove(password);
            Grid.SetColumn(remove, 1);
            grid.Children.Add(remove);

            PasswordsPanel.Children.Add(grid);
        }
    }

    private async void OnAddPassword(object sender, RoutedEventArgs e)
    {
        var box = new PasswordBox { Header = "Password", MinWidth = 320 };
        var dialog = new ContentDialog
        {
            Title = "Add archive password",
            Content = box,
            PrimaryButtonText = "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        box.PasswordChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.Password.Length > 0;

        if (await DialogService.ShowAsync(dialog, this) == ContentDialogResult.Primary)
        {
            AppServices.Passwords.Add(box.Password);

            // Archives that were waiting for a password get another try.
            foreach (var item in AppServices.Downloads.Items.Where(i => i.Extraction == Core.Downloads.ExtractState.NeedsPassword))
            {
                AppServices.Downloads.Extract(item);
            }
        }
    }

    private void Load()
    {
        _loading = true;
        var s = AppServices.Settings.Current;
        FolderText.Text = s.DownloadDirectory;
        SubfolderToggle.IsOn = s.SubfolderPerPackage;
        ExtractToggle.IsOn = s.ExtractArchives;
        VerifyToggle.IsOn = s.VerifyChecksums;
        DeleteArchiveToggle.IsOn = s.DeleteArchiveAfterExtract;
        ConcurrentBox.Value = s.MaxConcurrentDownloads;
        ConnectionsBox.Value = s.ConnectionsPerDownload;
        SpeedBox.Value = s.SpeedLimitKBps;
        RetriesBox.Value = s.AutoRetries;
        ClipboardToggle.IsOn = s.MonitorClipboard;
        HistoryToggle.IsOn = s.KeepHistory;
        ShowWatchFolder(s);
        ResumeToggle.IsOn = s.ResumeOnStartup;
        TrayToggle.IsOn = s.CloseToTray;
        NotifyToggle.IsOn = s.NotifyOnComplete;
        KeepAwakeToggle.IsOn = s.KeepAwake;
        ThemeBox.SelectedIndex = (int)s.Theme;

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = $"Haul {version?.ToString(3)}";
        _loading = false;
    }

    private void OnToggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        AppServices.Settings.Update(s =>
        {
            s.SubfolderPerPackage = SubfolderToggle.IsOn;
            s.ExtractArchives = ExtractToggle.IsOn;
            s.VerifyChecksums = VerifyToggle.IsOn;
            s.DeleteArchiveAfterExtract = DeleteArchiveToggle.IsOn;
            s.MonitorClipboard = ClipboardToggle.IsOn;
            s.KeepHistory = HistoryToggle.IsOn;
            s.WatchFolderAutoStart = WatchAutoStartBox.IsChecked == true;
            s.ResumeOnStartup = ResumeToggle.IsOn;
            s.CloseToTray = TrayToggle.IsOn;
            s.NotifyOnComplete = NotifyToggle.IsOn;
            s.KeepAwake = KeepAwakeToggle.IsOn;
        });
    }

    private void OnNumberChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue))
        {
            if (!_loading && double.IsNaN(args.NewValue))
            {
                sender.Value = args.OldValue;
            }
            return;
        }

        AppServices.Settings.Update(s =>
        {
            s.MaxConcurrentDownloads = (int)ConcurrentBox.Value;
            s.ConnectionsPerDownload = (int)ConnectionsBox.Value;
            s.SpeedLimitKBps = (int)SpeedBox.Value;
            s.AutoRetries = (int)RetriesBox.Value;
        });
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeBox.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }

        AppServices.Settings.Update(s => s.Theme = Enum.Parse<AppTheme>(tag));
    }

    private void ShowWatchFolder(Haul.Core.Settings.HaulSettings s)
    {
        var on = !string.IsNullOrWhiteSpace(s.WatchFolder);
        WatchText.Text = on
            ? $"{s.WatchFolder}\n.txt, .crawljob, .url and .html files saved here are added, then moved to its {FolderWatchService.AddedFolder} folder."
            : "Off. Choose a folder: link lists saved there (.txt, .crawljob, .url, .html) are added by themselves.";
        WatchOffButton.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        WatchAutoStartBox.IsChecked = s.WatchFolderAutoStart;
        WatchAutoStartBox.IsEnabled = on;
    }

    private async void OnChooseWatchFolder(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker(App.MainWindow!.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            AppServices.Settings.Update(s => s.WatchFolder = folder.Path);
            ShowWatchFolder(AppServices.Settings.Current);
        }
    }

    private void OnWatchOff(object sender, RoutedEventArgs e)
    {
        AppServices.Settings.Update(s => s.WatchFolder = "");
        ShowWatchFolder(AppServices.Settings.Current);
    }

    private async void OnChangeFolder(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker(App.MainWindow!.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null)
        {
            return;
        }

        var previous = AppServices.Settings.Current.DownloadDirectory;
        AppServices.Settings.Update(s => s.DownloadDirectory = folder.Path);
        FolderText.Text = folder.Path;

        // Keep the link grabber's destination in step unless the user picked another one there.
        var grabber = App.MainWindow.Grabber;
        if (string.Equals(grabber.Destination, previous, StringComparison.OrdinalIgnoreCase))
        {
            grabber.Destination = folder.Path;
        }
    }

    private void OnOpenDataFolder(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(AppServices.DataDirectory) { UseShellExecute = true });
}
