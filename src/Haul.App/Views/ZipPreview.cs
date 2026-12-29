using Haul.Core.Archives;
using Haul.Core.Util;
using Haul.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Haul.Views;

/// <summary>Shows what's in a ZIP that isn't downloaded yet: its folders and files, with a search box.</summary>
internal static class ZipPreview
{
    private const int MaxFound = 500;

    public static async Task ShowAsync(FrameworkElement owner, string name, Func<CancellationToken, Task<IReadOnlyList<ZipItem>>> list)
    {
        var caption = (Style)Application.Current.Resources["CaptionStyle"];
        var status = new TextBlock { Text = "Reading its table of contents…", Style = caption, TextWrapping = TextWrapping.Wrap };
        var ring = new ProgressRing { IsActive = true, Margin = new Thickness(0, 24, 0, 24) };
        var search = new TextBox { PlaceholderText = "Search", Visibility = Visibility.Collapsed };
        var tree = new TreeView { SelectionMode = TreeViewSelectionMode.None, CanDragItems = false, CanReorderItems = false, Height = 340, Visibility = Visibility.Collapsed };
        var found = new ListView { SelectionMode = ListViewSelectionMode.None, Height = 340, Visibility = Visibility.Collapsed };
        var panel = new StackPanel { Spacing = 10, Width = 480 };
        foreach (var part in new UIElement[] { status, ring, search, tree, found })
        {
            panel.Children.Add(part);
        }

        // Each folder is filled when it's opened, so a ZIP with thousands of files shows at once.
        var folders = new Dictionary<TreeViewNode, ZipFolder>();
        var dialog = new ContentDialog { Title = name, Content = panel, CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close };
        using var closed = new CancellationTokenSource();
        dialog.Opened += async (_, _) =>
        {
            IReadOnlyList<ZipItem> items;
            try
            {
                items = await list(closed.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                ring.Visibility = Visibility.Collapsed;
                status.Text = ex is ZipPreviewException ? ex.Message : "Haul couldn't look inside: " + ex.Message;
                return;
            }

            ring.Visibility = Visibility.Collapsed;
            var root = ZipFolder.Build(items);
            status.Text = $"{Count(items.Count)} · {FileNames.FormatBytes(root.Size)} unpacked"
                + (items.Any(i => i.Encrypted) ? " · protected with a password" : "");
            Fill(tree.RootNodes, root);
            // A ZIP with everything in one folder opens straight into it.
            if (tree.RootNodes is [{ HasUnrealizedChildren: true } only])
            {
                Expand(only);
            }
            tree.Visibility = search.Visibility = Visibility.Visible;

            search.TextChanged += (_, _) =>
            {
                var words = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                tree.Visibility = words.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                found.Visibility = words.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                if (words.Length > 0)
                {
                    var hits = items.Where(i => words.All(w => i.Path.Contains(w, StringComparison.CurrentCultureIgnoreCase))).Take(MaxFound).ToList();
                    found.ItemsSource = hits.Count == 0 ? ["Nothing found"] : hits.Select(i => $"{i.Path}  ·  {FileNames.FormatBytes(i.Size)}").ToList();
                }
            };
        };

        tree.Expanding += (_, args) =>
        {
            if (args.Node.HasUnrealizedChildren && folders.TryGetValue(args.Node, out var folder))
            {
                Fill(args.Node.Children, folder);
                args.Node.HasUnrealizedChildren = false;
            }
        };

        await DialogService.ShowAsync(dialog, owner);
        await closed.CancelAsync();

        void Expand(TreeViewNode node)
        {
            Fill(node.Children, folders[node]);
            node.HasUnrealizedChildren = false;
            node.IsExpanded = true;
        }

        void Fill(IList<TreeViewNode> nodes, ZipFolder folder)
        {
            foreach (var child in folder.Folders.Values)
            {
                var node = new TreeViewNode { Content = $"📁 {child.Name}  ·  {FileNames.FormatBytes(child.Size)}", HasUnrealizedChildren = true };
                folders[node] = child;
                nodes.Add(node);
            }
            foreach (var file in folder.Files)
            {
                nodes.Add(new TreeViewNode { Content = $"{file.Path[(file.Path.LastIndexOf('/') + 1)..]}  ·  {FileNames.FormatBytes(file.Size)}  ·  {file.Modified:d}" });
            }
        }

        static string Count(int files) => files == 1 ? "1 file" : $"{files:N0} files";
    }
}
