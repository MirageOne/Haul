using Haul.Core.Downloads;
using Haul.Core.Util;
using Haul.Services;
using Haul.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;

namespace Haul.Views;

/// <summary>One finished download in the history list.</summary>
public sealed class HistoryRow(HistoryEntry entry)
{
    public HistoryEntry Entry { get; } = entry;

    public string FileName => Entry.FileName;

    public string Glyph { get; } = DownloadItemViewModel.GlyphFor(entry.FileName);

    public bool Exists { get; } = File.Exists(entry.FullPath);

    public string Detail => string.Join(" · ", new[]
    {
        Entry.Size > 0 ? FileNames.FormatBytes(Entry.Size) : null,
        Entry.Host,
        string.IsNullOrEmpty(Entry.Package) || Entry.Package == Path.GetFileNameWithoutExtension(Entry.FileName) ? null : Entry.Package,
        Exists ? null : "File no longer there",
    }.Where(p => !string.IsNullOrEmpty(p)));

    public string When => Entry.CompletedAt.ToLocalTime().ToString("g");

    public bool Matches(string query) =>
        Entry.FileName.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Entry.Url.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Entry.Package.Contains(query, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Every finished download, newest first, also after it left the downloads list.</summary>
public sealed partial class HistoryPage : Page
{
    private List<HistoryRow> _rows = [];

    public HistoryPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            AppServices.History.Changed += OnHistoryChanged;
            Reload();
        };
        Unloaded += (_, _) => AppServices.History.Changed -= OnHistoryChanged;
    }

    private static HistoryStore History => AppServices.History;

    private void OnHistoryChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Reload);

    private void Reload()
    {
        _rows = [.. History.Entries.Select(e => new HistoryRow(e))];
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = SearchBox.Text.Trim();
        var shown = query.Length == 0 ? _rows : [.. _rows.Where(r => r.Matches(query))];
        List.ItemsSource = shown;

        var total = _rows.Count;
        var size = _rows.Where(r => r.Entry.Size > 0).Sum(r => r.Entry.Size);
        SummaryText.Text = total == 0
            ? ""
            : $"{total} download{(total == 1 ? "" : "s")} · {FileNames.FormatBytes(size)}"
              + (query.Length > 0 ? $" · {shown.Count} shown" : "")
              + (AppServices.Settings.Current.KeepHistory ? "" : " · not recording (turned off in Settings)");
        ClearButton.IsEnabled = total > 0;

        EmptyState.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        (EmptyTitle.Text, EmptyText.Text) = total == 0
            ? ("No history yet", AppServices.Settings.Current.KeepHistory
                ? "Every download that finishes is listed here, and stays here after you remove it from the downloads list."
                : "Turn on \"Keep a history of downloads\" in Settings to list finished downloads here.")
            : ("Nothing matches", "Try another part of the file name, link or package.");
    }

    private void OnSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => ApplyFilter();

    private List<HistoryRow> Selected(object? clicked)
    {
        var selected = List.SelectedItems.OfType<HistoryRow>().ToList();
        return clicked is HistoryRow row && !selected.Contains(row) ? [row] : selected;
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is HistoryRow { Exists: true } row)
        {
            ShellService.OpenFile(row.Entry.FullPath);
        }
    }

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var rows = Selected((args.OriginalSource as FrameworkElement)?.DataContext);
        if (rows.Count == 0)
        {
            return;
        }

        args.Handled = true;
        var menu = new MenuFlyout();
        var single = rows.Count == 1 ? rows[0] : null;
        if (single is { Exists: true })
        {
            Add(menu, "Open", "\uE8E5", () => ShellService.OpenFile(single.Entry.FullPath));
            Add(menu, "Show in folder", "\uE838", () => ShellService.ShowInFolder(single.Entry.FullPath));
        }
        else if (single is not null && Directory.Exists(single.Entry.Directory))
        {
            Add(menu, "Open folder", "\uE838", () => ShellService.OpenFile(single.Entry.Directory));
        }

        Add(menu, "Download again", "\uE896", () =>
        {
            // Through the link grabber, so the link is checked first and nothing is overwritten.
            App.MainWindow!.AddLinks(string.Join(Environment.NewLine, rows.Select(r => r.Entry.Url)), navigate: true);
        });
        Add(menu, rows.Count == 1 ? "Copy link" : "Copy links", "\uE8C8", () =>
        {
            var text = string.Join(Environment.NewLine, rows.Select(r => r.Entry.Url));
            App.MainWindow!.Clipboard.Ignore(text);
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        });
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(menu, "Remove from history", "\uE711", () => History.Remove(rows.Select(r => r.Entry.Id)));

        if (args.TryGetPosition(sender, out var point))
        {
            menu.ShowAt(sender, point);
        }
        else
        {
            menu.ShowAt(sender as FrameworkElement);
        }
    }

    private static void Add(MenuFlyout menu, string text, string glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private async void OnClear(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Clear the history?",
            Content = new TextBlock
            {
                Text = $"This forgets all {_rows.Count} finished downloads listed here. Your files and the downloads list stay as they are.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Clear",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogService.ShowAsync(dialog, this) == ContentDialogResult.Primary)
        {
            History.Clear();
        }
    }
}
