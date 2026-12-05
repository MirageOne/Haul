using System.Diagnostics;
using System.Reflection;
using Haul.Core.Scripts;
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
        BuildScripts();
        ShowRemote();
        ShowBrowser();
        ShowUpdates();
        ShowVideoTools();
        AppServices.Videos.Changed += OnVideoToolsChanged;
        Unloaded += (_, _) => AppServices.Videos.Changed -= OnVideoToolsChanged;
        UpdateService.Changed += OnUpdatesChanged;
        Unloaded += (_, _) => UpdateService.Changed -= OnUpdatesChanged;
        BrowserService.StatusChanged += OnBrowserStatusChanged;
        Unloaded += (_, _) => BrowserService.StatusChanged -= OnBrowserStatusChanged;
        AppServices.Settings.Changed += OnSettingsChanged;
        RemoteService.StatusChanged += OnRemoteStatusChanged;
        Unloaded += (_, _) => RemoteService.StatusChanged -= OnRemoteStatusChanged;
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
        BuildScripts();
        ShowRemote();
        ShowBrowser();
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

    private void OnUpdatesChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ShowUpdates);

    private void ShowUpdates()
    {
        AutoUpdateBox.IsChecked = AppServices.Settings.Current.CheckForUpdates;
        CheckUpdatesButton.IsEnabled = !UpdateService.IsChecking && UpdateService.Progress is null;
        var result = UpdateService.Result;
        var when = UpdateService.CheckedAt is { } at ? $" (checked {at:t})" : "";
        InstallUpdateButton.Visibility = result?.Status == Core.Updates.UpdateCheckStatus.Available ? Visibility.Visible : Visibility.Collapsed;
        InstallUpdateButton.Content = UpdateService.CanInstall ? "Update now" : "Open the release page";
        InstallUpdateButton.IsEnabled = UpdateService.Progress is null;
        UpdateStatus.Text = UpdateService.IsChecking ? "Checking…"
            : UpdateService.Progress is { } p ? $"Downloading the update… {p:P0}"
            : UpdateService.InstallError is { } error ? "Couldn't update: " + error
            : result switch
            {
                null => $"Haul {UpdateService.CurrentVersion.ToString(3)}. Updates come from Haul's releases on GitHub.",
                { Status: Core.Updates.UpdateCheckStatus.UpToDate } => $"Haul {UpdateService.CurrentVersion.ToString(3)} is up to date{when}.",
                { Status: Core.Updates.UpdateCheckStatus.Available, Update: { } u } => $"Haul {u.Version.ToString(3)} is available (you have {UpdateService.CurrentVersion.ToString(3)})."
                    + (UpdateService.CanInstall ? "" : " This is a development build, so it can't update itself."),
                _ => $"Couldn't check{when}: {result.Message}",
            };
    }

    private void OnCheckUpdates(object sender, RoutedEventArgs e) => _ = UpdateService.CheckAsync();

    private async void OnInstallUpdate(object sender, RoutedEventArgs e)
    {
        if (UpdateService.Result?.Update is not { } update)
        {
            return;
        }
        if (!UpdateService.CanInstall)
        {
            Process.Start(new ProcessStartInfo(update.PageUrl) { UseShellExecute = true });
            return;
        }
        if (await UpdateService.InstallAsync(update))
        {
            App.MainWindow?.ExitApp();
        }
    }

    private void OnAutoUpdateClick(object sender, RoutedEventArgs e) =>
        AppServices.Settings.Update(s => s.CheckForUpdates = AutoUpdateBox.IsChecked == true);

    private void OnBrowserStatusChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ShowBrowser);

    private void ShowBrowser()
    {
        var s = AppServices.Settings.Current;
        var loading = _loading;
        _loading = true;
        BrowserToggle.IsOn = s.BrowserIntegration;
        _loading = loading;

        BrowserPanel.Visibility = s.BrowserIntegration ? Visibility.Visible : Visibility.Collapsed;
        BrowserStatus.Text = BrowserService.Error is { } error ? "Couldn't start: " + error
            : BrowserService.IsListening ? "On. Install the extension in your browser, then click its Haul button and choose Connect."
            : "Starting…";

        BrowsersPanel.Children.Clear();
        foreach (var browser in s.PairedBrowsers.OrderBy(b => b.PairedAt))
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = browser.Name });
            text.Children.Add(new TextBlock { Text = $"Connected {browser.PairedAt.LocalDateTime:g}", Style = (Style)Application.Current.Resources["CaptionStyle"] });
            grid.Children.Add(text);
            var origin = browser.Origin;
            var remove = IconButton("\uE711", $"Disconnect {browser.Name}");
            remove.Click += (_, _) => AppServices.Settings.Update(x => x.PairedBrowsers.RemoveAll(p => p.Origin == origin));
            Grid.SetColumn(remove, 1);
            grid.Children.Add(remove);
            BrowsersPanel.Children.Add(grid);
        }
    }

    private void OnBrowserToggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        AppServices.Settings.Update(s => s.BrowserIntegration = BrowserToggle.IsOn);
        ShowBrowser();
    }

    private async void OnInstallExtension(object sender, RoutedEventArgs e)
    {
        string folder;
        try
        {
            folder = Core.Browser.BrowserExtension.ExtractTo(BrowserService.ExtensionDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BrowserStatus.Text = "Couldn't unpack the extension: " + ex.Message;
            return;
        }

        var steps = new StackPanel { Spacing = 12, MaxWidth = 480 };
        void Para(string text, bool caption = false) => steps.Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Style = caption ? (Style)Application.Current.Resources["CaptionStyle"] : null,
        });
        Para("The extension is in this folder:");
        Para(folder, caption: true);
        Para("Edge or Chrome: open edge://extensions (or chrome://extensions), turn on Developer mode, choose \"Load unpacked\" and pick that folder.");
        Para("Firefox: open about:debugging, choose This Firefox > Load Temporary Add-on and pick manifest.json in that folder. Firefox removes it when it closes, until the extension is published.");
        Para("Then click the Haul button in the browser's toolbar and choose Connect. Haul asks you to allow it.");

        var dialog = new ContentDialog
        {
            Title = "Install the browser extension",
            Content = new ScrollViewer { Content = steps },
            PrimaryButtonText = "Open the folder",
            SecondaryButtonText = "Copy the path",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
        };
        switch (await DialogService.ShowAsync(dialog, this))
        {
            case ContentDialogResult.Primary:
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
                break;
            case ContentDialogResult.Secondary:
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(folder);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                break;
        }
    }

    private bool _showKey;

    private void OnRemoteStatusChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ShowRemote);

    private void ShowRemote()
    {
        var s = AppServices.Settings.Current;
        var loading = _loading;
        _loading = true;
        RemoteToggle.IsOn = s.RemoteEnabled;
        RemotePortBox.Value = s.RemotePort;
        RemoteNetworkBox.IsChecked = s.RemoteAllowNetwork;
        _loading = loading;

        RemotePanel.Visibility = s.RemoteEnabled ? Visibility.Visible : Visibility.Collapsed;
        var key = RemoteService.Key;
        RemoteKeyText.Text = _showKey ? key : key.Length > 4 ? "••••-••••-••••-" + key[^4..] : "";
        RemoteShowKeyButton.Content = _showKey ? "Hide" : "Show";

        if (!s.RemoteEnabled)
        {
            return;
        }

        if (RemoteService.Error is { } error)
        {
            RemoteStatus.Text = "Couldn't start: " + error;
        }
        else if (RemoteService.Port is not { } port)
        {
            RemoteStatus.Text = "Starting…";
        }
        else if (!s.RemoteAllowNetwork)
        {
            RemoteStatus.Text = $"On. Open http://localhost:{port} in a browser on this PC.";
        }
        else
        {
            var addresses = Core.Remote.RemoteControl.LocalAddresses();
            RemoteStatus.Text = addresses.Count == 0
                ? $"On, on port {port}. This PC doesn't seem to be on a home network right now."
                : $"On. Open {string.Join(" or ", addresses.Select(a => $"http://{a}:{port}"))} on your phone (on the same Wi-Fi). "
                  + "If Windows asks whether to allow Haul on private networks, allow it.";
        }
    }

    private void OnRemoteToggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        if (RemoteToggle.IsOn)
        {
            RemoteService.MakeKey();
        }
        AppServices.Settings.Update(s => s.RemoteEnabled = RemoteToggle.IsOn);
        ShowRemote();
    }

    private void OnRemotePortChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(sender.Value) || (int)sender.Value == AppServices.Settings.Current.RemotePort)
        {
            return;
        }
        AppServices.Settings.Update(s => s.RemotePort = (int)sender.Value);
    }

    private void OnRemoteNetworkClick(object sender, RoutedEventArgs e) =>
        AppServices.Settings.Update(s => s.RemoteAllowNetwork = RemoteNetworkBox.IsChecked == true);

    private void OnShowRemoteKey(object sender, RoutedEventArgs e)
    {
        _showKey = !_showKey;
        ShowRemote();
    }

    private void OnCopyRemoteLink(object sender, RoutedEventArgs e)
    {
        var s = AppServices.Settings.Current;
        var host = s.RemoteAllowNetwork ? Core.Remote.RemoteControl.LocalAddresses().FirstOrDefault() ?? "localhost" : "localhost";
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText($"http://{host}:{s.RemotePort}/#key={RemoteService.Key}");
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        RemoteStatus.Text = "Link copied. Anyone with it can control Haul, so only share it with your own devices.";
    }

    private async void OnNewRemoteKey(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Make a new access key?",
            Content = "Devices using the current key are signed out and need the new one.",
            PrimaryButtonText = "New key",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogService.ShowAsync(dialog, this) == ContentDialogResult.Primary)
        {
            RemoteService.MakeKey(replace: true);
            _showKey = true;
            ShowRemote();
        }
    }

    private void BuildScripts()
    {
        ScriptsPanel.Children.Clear();
        var scripts = AppServices.Settings.Current.Scripts.OrderBy(r => r.Event).ToList();
        if (scripts.Count == 0)
        {
            ScriptsPanel.Children.Add(new TextBlock { Text = "No scripts.", Style = (Style)Application.Current.Resources["CaptionStyle"] });
            return;
        }

        foreach (var script in scripts)
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var id = script.Id;
            var toggle = new ToggleSwitch { IsOn = script.Enabled, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(toggle, "Script on");
            toggle.Toggled += (_, _) => UpdateScript(id, r => r.Enabled = toggle.IsOn);
            grid.Children.Add(toggle);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Opacity = script.Enabled ? 1 : 0.6 };
            text.Children.Add(new TextBlock { Text = ScriptRunner.Describe(script.Event) });
            text.Children.Add(new TextBlock
            {
                Text = $"{script.Program} {script.Arguments}".Trim(),
                Style = (Style)Application.Current.Resources["CaptionStyle"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var edit = IconButton("\uE70F", "Edit script");
            edit.Click += (_, _) => _ = EditScriptAsync(script);
            Grid.SetColumn(edit, 2);
            grid.Children.Add(edit);

            var remove = IconButton("\uE711", "Remove script");
            remove.Click += (_, _) => AppServices.Settings.Update(s => s.Scripts.RemoveAll(r => r.Id == id));
            Grid.SetColumn(remove, 3);
            grid.Children.Add(remove);

            ScriptsPanel.Children.Add(grid);
        }
    }

    private static void UpdateScript(Guid id, Action<EventScript> change) => AppServices.Settings.Update(s =>
    {
        if (s.Scripts.FirstOrDefault(r => r.Id == id) is { } script)
        {
            change(script);
        }
    });

    private void OnAddScript(object sender, RoutedEventArgs e) => _ = EditScriptAsync(null);

    private void OnOpenScriptLog(object sender, RoutedEventArgs e)
    {
        var path = AppServices.ScriptLogPath;
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "");
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>Values to try a script with: the newest finished download, or made-up ones.</summary>
    private static Dictionary<string, string> SampleValues(ScriptEvent e)
    {
        var item = AppServices.Downloads.Items.Where(i => i.Status == Core.Downloads.DownloadStatus.Completed)
            .OrderByDescending(i => i.CompletedAt).FirstOrDefault();
        var folder = item?.Directory ?? AppServices.Settings.Current.DownloadDirectory;
        return new Dictionary<string, string>
        {
            ["event"] = e.ToString(),
            ["file"] = item?.FullPath ?? Path.Combine(folder, "example.zip"),
            ["name"] = item?.FileName ?? "example.zip",
            ["folder"] = folder,
            ["url"] = item?.Url ?? "https://example.com/example.zip",
            ["package"] = item?.Package ?? "example",
            ["size"] = (item is null ? 1024 : Math.Max(item.TotalBytes, item.ReceivedBytes)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["extracted"] = item?.ExtractedTo ?? "",
            ["error"] = e == ScriptEvent.DownloadFailed ? "The server answered 404 (not found)." : "",
            ["count"] = "1",
        };
    }

    /// <summary>The add / edit script dialog.</summary>
    private async Task EditScriptAsync(EventScript? existing)
    {
        var script = existing?.Clone() ?? new EventScript { Event = ScriptEvent.PackageFinished };

        var when = new ComboBox { Header = "When", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var e in Enum.GetValues<ScriptEvent>())
        {
            when.Items.Add(ScriptRunner.Describe(e));
        }
        when.SelectedIndex = (int)script.Event;

        var program = new TextBox { Header = "Program or script", Text = script.Program, PlaceholderText = @"C:\Scripts\after-download.ps1" };
        var browse = new Button { Content = "Browse…", VerticalAlignment = VerticalAlignment.Bottom };
        browse.Click += async (_, _) =>
        {
            var picker = new FileOpenPicker(App.MainWindow!.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            foreach (var type in (string[])[".exe", ".bat", ".cmd", ".ps1", "*"])
            {
                picker.FileTypeFilter.Add(type);
            }
            if (await picker.PickSingleFileAsync() is { } picked)
            {
                program.Text = picked.Path;
            }
        };
        var programRow = new Grid { ColumnSpacing = 8 };
        programRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        programRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        programRow.Children.Add(program);
        Grid.SetColumn(browse, 1);
        programRow.Children.Add(browse);

        var arguments = new TextBox { Header = "Arguments", Text = script.Arguments, PlaceholderText = "\"{file}\" \"{package}\"" };
        var help = new TextBlock
        {
            Style = (Style)Application.Current.Resources["CaptionStyle"],
            TextWrapping = TextWrapping.Wrap,
            Text = string.Join(", ", ScriptRunner.Placeholders.Select(p => $"{{{p.Name}}} {p.Meaning}"))
                + ". The same values are in environment variables (HAUL_FILE, HAUL_PACKAGE…).",
        };

        var show = new CheckBox { Content = "Show its window", IsChecked = script.ShowWindow };

        var result = new TextBlock { Style = (Style)Application.Current.Resources["CaptionStyle"], TextWrapping = TextWrapping.Wrap };
        var test = new Button { Content = "Try it" };
        ToolTipService.SetToolTip(test, "Run it now with the newest finished download");
        test.Click += async (_, _) =>
        {
            var trial = new EventScript { Event = (ScriptEvent)when.SelectedIndex, Program = program.Text, Arguments = arguments.Text, ShowWindow = show.IsChecked == true };
            if (trial.Program.Trim().Length == 0)
            {
                result.Text = "Choose a program first.";
                return;
            }
            test.IsEnabled = false;
            result.Text = "Running…";
            var outcome = await Task.Run(() => AppServices.Scripts.RunAsync(trial, SampleValues(trial.Event)));
            result.Text = "Ran it: " + outcome + ".";
            test.IsEnabled = true;
        };
        var testRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        testRow.Children.Add(test);
        result.VerticalAlignment = VerticalAlignment.Center;
        testRow.Children.Add(result);

        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], Visibility = Visibility.Collapsed };

        var panel = new StackPanel { Spacing = 16, MinWidth = 420, MaxWidth = 520 };
        panel.Children.Add(when);
        panel.Children.Add(programRow);
        panel.Children.Add(arguments);
        panel.Children.Add(help);
        panel.Children.Add(show);
        panel.Children.Add(testRow);
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            Title = existing is null ? "Add event script" : "Edit event script",
            Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = existing is null ? "Add" : "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (program.Text.Trim().Length == 0)
            {
                error.Text = "Choose a program or script to run.";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };

        if (await DialogService.ShowAsync(dialog, this) != ContentDialogResult.Primary)
        {
            return;
        }

        script.Event = (ScriptEvent)when.SelectedIndex;
        script.Program = program.Text.Trim();
        script.Arguments = arguments.Text.Trim();
        script.ShowWindow = show.IsChecked == true;
        AppServices.Settings.Update(s =>
        {
            var index = s.Scripts.FindIndex(r => r.Id == script.Id);
            if (index >= 0)
            {
                s.Scripts[index] = script;
            }
            else
            {
                s.Scripts.Add(script);
            }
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
        VideoQualityBox.SelectedIndex = (int)s.VideoQuality;
        ConvertVideosToggle.IsOn = s.ConvertVideosToMp4;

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
            s.ConvertVideosToMp4 = ConvertVideosToggle.IsOn;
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

    private void OnVideoQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || VideoQualityBox.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }

        AppServices.Settings.Update(s => s.VideoQuality = Enum.Parse<VideoQuality>(tag));
        ShowVideoTools();
    }

    private void OnVideoToolsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ShowVideoTools);

    private void ShowVideoTools()
    {
        var tools = AppServices.Videos;
        var ytDlp = tools.YtDlp;
        YtDlpStatus.Text = ytDlp is null
            ? "Needed for YouTube, Vimeo, Twitch, SoundCloud and other video sites. Haul downloads it from yt-dlp's GitHub releases (about 25 MB), checks it, and keeps it up to date."
            : ytDlp == tools.OwnYtDlp
                ? $"Version {tools.YtDlpVersion ?? "unknown"}, kept up to date by Haul (checked daily)."
                : $"Using {ytDlp} (on the PATH). Get Haul's own copy to have it kept up to date.";
        YtDlpButton.Content = ytDlp == tools.OwnYtDlp ? "Update now" : "Get yt-dlp";

        var ffmpeg = tools.Ffmpeg;
        var audio = AppServices.Settings.Current.VideoQuality == VideoQuality.AudioOnly;
        FfmpegStatus.Text = ffmpeg is null
            ? audio
                ? "Not needed for sound only. For video: sites send the best qualities (and on YouTube, most videos) as separate video and sound, which FFmpeg joins."
                : "Needed for most YouTube videos and the best qualities elsewhere: sites send them as separate video and sound, which FFmpeg joins. About 150 MB, from yt-dlp's FFmpeg builds."
            : ffmpeg == tools.OwnFfmpeg ? "Installed. Video and sound are joined into one MP4." : $"Using {ffmpeg} (on the PATH).";
        FfmpegButton.Visibility = ffmpeg == tools.OwnFfmpeg ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnGetYtDlp(object sender, RoutedEventArgs e) =>
        await InstallToolAsync(YtDlpButton, YtDlpProgress, YtDlpStatus, p => AppServices.Videos.InstallYtDlpAsync(p, CancellationToken.None), "yt-dlp");

    private async void OnGetFfmpeg(object sender, RoutedEventArgs e) =>
        await InstallToolAsync(FfmpegButton, FfmpegProgress, FfmpegStatus, p => AppServices.Videos.InstallFfmpegAsync(p, CancellationToken.None), "FFmpeg");

    private async Task InstallToolAsync(Button button, ProgressBar bar, TextBlock status, Func<IProgress<double>, Task> install, string name)
    {
        button.IsEnabled = false;
        bar.Value = 0;
        bar.IsIndeterminate = true;
        bar.Visibility = Visibility.Visible;
        try
        {
            await Task.Run(() => install(new Progress<double>(p => DispatcherQueue.TryEnqueue(() =>
            {
                bar.IsIndeterminate = false;
                bar.Value = p;
            }))));
            ShowVideoTools();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            status.Text = $"Couldn't get {name}: {ex.Message}";
        }
        finally
        {
            button.IsEnabled = true;
            bar.Visibility = Visibility.Collapsed;
        }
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
            ? $"{s.WatchFolder}\n.txt, .crawljob, .url, .html and .meta4 files saved here are added, then moved to its {FolderWatchService.AddedFolder} folder."
            : "Off. Choose a folder: link lists saved there (.txt, .crawljob, .url, .html, .meta4) are added by themselves.";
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
