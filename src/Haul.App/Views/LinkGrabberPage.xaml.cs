using Haul.Core.Archives;
using Haul.Core.Links;
using Haul.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Haul.Views;

public sealed partial class LinkGrabberPage : Page
{
    public LinkGrabberPage()
    {
        InitializeComponent();
        Loaded += (_, _) => ViewModel.RecheckDuplicates();
    }

    public LinkGrabberViewModel ViewModel => App.MainWindow!.Grabber;

    public bool HasChecked(int count) => count > 0;

    private async void Analyze()
    {
        var text = LinkInput.Text;
        if (string.IsNullOrWhiteSpace(text) || Services.DialogService.IsOpen)
        {
            return;
        }

        var added = 0;
        var (ranges, rest) = LinkRange.Find(text);
        if (ranges.Count > 0)
        {
            // Brackets are allowed in file names too ("Show [1-12].zip"), so ask what these mean.
            switch (await AskAboutRangesAsync(ranges))
            {
                case ContentDialogResult.Primary:
                    added = ranges.Sum(ViewModel.AddRange);
                    text = rest;
                    break;
                case ContentDialogResult.None:
                    return;
            }
        }

        added += ViewModel.AddText(text);
        if (added == 0)
        {
            App.MainWindow!.ShowToast("No new links found", "The text has no web links that are not already listed.");
        }
        else
        {
            LinkInput.Text = "";
            if (ViewModel.FoundPassword is not null)
            {
                App.MainWindow!.ShowToast("Archive password found",
                    "It's used to extract these downloads. Change it with ⋯ > Archive password.", InfoBarSeverity.Success);
            }
        }
    }

    /// <summary>Shows what the ranges stand for. Primary: all of those links; Secondary: take them as written; None: cancel.</summary>
    private async Task<ContentDialogResult> AskAboutRangesAsync(IReadOnlyList<LinkRange> ranges)
    {
        var total = ranges.Sum(r => r.Count);
        var tooMany = total > LinkRange.Max;
        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        foreach (var range in ranges.Take(5))
        {
            var lines = new StackPanel { Spacing = 2 };
            lines.Children.Add(new TextBlock { Text = $"{range.Count:N0} links", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            foreach (var line in range.Links.Count == 0 ? [range.Pattern] : new[] { range.Links[0], range.Links[1], "…", range.Links[^1] }.Distinct())
            {
                lines.Children.Add(new TextBlock { Text = line, TextTrimming = TextTrimming.CharacterEllipsis, Style = (Style)Application.Current.Resources["CaptionStyle"] });
            }
            panel.Children.Add(lines);
        }
        if (ranges.Count > 5)
        {
            panel.Children.Add(new TextBlock { Text = $"…and {ranges.Count - 5} more ranges" });
        }
        if (tooMany)
        {
            panel.Children.Add(new TextBlock { Text = $"That's more than the {LinkRange.Max:N0} links Haul adds at once. Use a smaller range.", TextWrapping = TextWrapping.Wrap });
        }

        return await Services.DialogService.ShowAsync(new ContentDialog
        {
            Title = tooMany ? "Too many links" : $"Add {total:N0} links?",
            Content = panel,
            PrimaryButtonText = tooMany ? "" : $"Add {total:N0} links",
            SecondaryButtonText = "Use as written",
            CloseButtonText = "Cancel",
            DefaultButton = tooMany ? ContentDialogButton.Close : ContentDialogButton.Primary,
        }, this);
    }

    private void OnLookInside(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LinkRowViewModel row)
        {
            _ = ZipPreview.ShowAsync(this, row.FileName, token => RemoteZip.ListAsync(Services.AppServices.Http, row.Uri, token));
        }
    }

    private void OnAnalyze(object sender, RoutedEventArgs e) => Analyze();

    private void OnInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (e.Key == VirtualKey.Enter && ctrl)
        {
            e.Handled = true;
            Analyze();
        }
    }

    private void OnStart(object sender, RoutedEventArgs e) => Start(startNow: true);

    private void OnAddPaused(object sender, RoutedEventArgs e) => Start(startNow: false);

    private void Start(bool startNow)
    {
        var count = ViewModel.StartChecked(startNow);
        if (count > 0)
        {
            App.MainWindow!.ShowDownloads();
            App.MainWindow.ShowToast(
                startNow ? $"Downloading {count} file{(count == 1 ? "" : "s")}" : $"Added {count} paused download{(count == 1 ? "" : "s")}",
                "",
                InfoBarSeverity.Success);
        }
    }

    private void OnOpenInBrowser(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LinkRowViewModel row)
        {
            BrowserWindow.Open(row.Uri);
        }
    }

    private void OnSelectAll(object sender, RoutedEventArgs e) => ViewModel.SetAllChecked(true);

    private void OnSelectNone(object sender, RoutedEventArgs e) => ViewModel.SetAllChecked(false);

    private void OnRemoveOffline(object sender, RoutedEventArgs e) => ViewModel.RemoveOffline();

    private void OnRemoveDuplicates(object sender, RoutedEventArgs e) => ViewModel.RemoveDuplicates();

    /// <summary>Sets the archive password of the selected links' packages (or of every link).</summary>
    private async void OnSetPassword(object sender, RoutedEventArgs e)
    {
        var selected = List.SelectedItems.OfType<LinkRowViewModel>().ToList();
        var rows = ViewModel.PackageRows(selected);
        if (rows.Count == 0)
        {
            return;
        }

        var packages = rows.Select(r => r.Package).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var box = new TextBox
        {
            Header = "Password",
            PlaceholderText = "Leave empty for none",
            Text = rows.Select(r => r.Password).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "",
        };
        var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = selected.Count == 0
                ? $"For every link in the list ({Describe(packages)})."
                : $"For every link in {Describe(packages)}.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(box);
        panel.Children.Add(new TextBlock
        {
            Text = "Haul extracts the archives with it, so it doesn't have to stop and ask. It's saved encrypted for your Windows account.",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionStyle"],
        });

        var dialog = new ContentDialog
        {
            Title = "Archive password",
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };

        if (await Services.DialogService.ShowAsync(dialog, this) == ContentDialogResult.Primary)
        {
            LinkGrabberViewModel.SetPassword(rows, box.Text.Trim());
        }

        static string Describe(List<string> packages) => packages.Count switch
        {
            1 => $"the package {packages[0]}",
            <= 3 => "the packages " + string.Join(", ", packages),
            _ => $"{packages.Count} packages",
        };
    }

    private void OnRemoveSelected(object sender, RoutedEventArgs e) =>
        ViewModel.Remove(List.SelectedItems.OfType<LinkRowViewModel>());

    private void OnClear(object sender, RoutedEventArgs e) => ViewModel.Clear();

    private async void OnChangeFolder(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker(App.MainWindow!.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            ViewModel.Destination = folder.Path;
        }
    }

    private void OnDragOver(object sender, DragEventArgs e) => MainWindow.CanDrop(e);

    private async void OnDrop(object sender, DragEventArgs e) => await App.MainWindow!.AddDroppedAsync(e.DataView);
}
