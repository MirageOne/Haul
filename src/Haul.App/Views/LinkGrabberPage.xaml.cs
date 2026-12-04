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

    private void Analyze()
    {
        var text = LinkInput.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var added = ViewModel.AddText(text);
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

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.Text) || e.DataView.Contains(StandardDataFormats.WebLink))
        {
            e.AcceptedOperation = DataPackageOperation.Link | DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Add links";
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.WebLink))
        {
            ViewModel.AddText((await e.DataView.GetWebLinkAsync()).AbsoluteUri);
        }
        else if (e.DataView.Contains(StandardDataFormats.Text))
        {
            ViewModel.AddText(await e.DataView.GetTextAsync());
        }
    }
}
