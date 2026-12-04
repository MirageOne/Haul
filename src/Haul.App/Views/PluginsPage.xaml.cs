using Haul.Core.Accounts;
using Haul.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Haul.Views;

public sealed partial class PluginsPage : Page
{
    public PluginsPage()
    {
        InitializeComponent();

        foreach (var plugin in AppServices.Plugins.LinkPlugins)
        {
            LinkPluginsPanel.Children.Add(PluginCard(plugin.Id, plugin.Name, plugin.Description, plugin.Examples));
        }

        foreach (var plugin in AppServices.Plugins.PagePlugins)
        {
            PagePluginsPanel.Children.Add(PluginCard(plugin.Id, plugin.Name, plugin.Description, []));
        }

        BuildAccounts();
        AppServices.Accounts.Changed += OnAccountsChanged;
        Unloaded += (_, _) => AppServices.Accounts.Changed -= OnAccountsChanged;
    }

    private void OnAccountsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(BuildAccounts);

    private static Border PluginCard(string id, string name, string description, IReadOnlyList<string> examples)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = name });
        text.Children.Add(new TextBlock { Text = description, Style = Caption() });
        foreach (var example in examples)
        {
            text.Children.Add(new TextBlock
            {
                Text = example,
                Style = Caption(),
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
                IsTextSelectionEnabled = true,
                Margin = new Thickness(0, example == examples[0] ? 4 : 0, 0, 0),
            });
        }

        var toggle = new ToggleSwitch
        {
            IsOn = !AppServices.Settings.Current.DisabledPlugins.Contains(id),
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(toggle, $"Use {name}");
        toggle.Toggled += (_, _) => AppServices.Settings.Update(s =>
        {
            s.DisabledPlugins.Remove(id);
            if (!toggle.IsOn)
            {
                s.DisabledPlugins.Add(id);
            }
        });

        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(text);
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(toggle);

        return new Border { Style = (Style)Application.Current.Resources["CardStyle"], Child = grid };
    }

    private static Style Caption() => (Style)Application.Current.Resources["CaptionStyle"];

    private void BuildAccounts()
    {
        AccountsPanel.Children.Clear();
        var accounts = AppServices.Accounts.Accounts.OrderBy(a => a.Host).ToList();
        NoAccountsText.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var account in accounts)
        {
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = account.Host });
            text.Children.Add(new TextBlock
            {
                Style = Caption(),
                Text = account.Kind == AccountKind.Token
                    ? $"Access token · added {account.AddedAt.LocalDateTime:d}"
                    : $"{account.UserName} · password · added {account.AddedAt.LocalDateTime:d}",
            });

            var remove = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Center };
            remove.Click += async (_, _) =>
            {
                var confirm = new ContentDialog
                {
                    Title = $"Remove the {account.Host} account?",
                    Content = "Haul forgets the saved token or password. Downloads from this site continue without signing in.",
                    PrimaryButtonText = "Remove",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await DialogService.ShowAsync(confirm, this) == ContentDialogResult.Primary)
                {
                    AppServices.Accounts.Remove(account.Id);
                }
            };

            var icon = new FontIcon { Glyph = account.Kind == AccountKind.Token ? "" : "", VerticalAlignment = VerticalAlignment.Center };
            var grid = new Grid { ColumnSpacing = 16 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(icon);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            Grid.SetColumn(remove, 2);
            grid.Children.Add(remove);

            AccountsPanel.Children.Add(new Border { Style = (Style)Application.Current.Resources["CardStyle"], Child = grid });
        }
    }

    private async void OnAddAccount(object sender, RoutedEventArgs e)
    {
        var host = new TextBox { Header = "Site", PlaceholderText = "github.com" };
        var kind = new ComboBox { Header = "Sign in with", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        kind.Items.Add("Access token");
        kind.Items.Add("User name and password");
        var user = new TextBox { Header = "User name", Visibility = Visibility.Collapsed };
        var secret = new PasswordBox { Header = "Token" };
        var hint = new TextBlock
        {
            Style = Caption(),
            Text = "For GitHub, create a fine-grained personal access token with read-only access (github.com → Settings → Developer settings). Without one, GitHub allows about 60 lookups an hour.",
        };
        var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };

        kind.SelectionChanged += (_, _) =>
        {
            var password = kind.SelectedIndex == 1;
            user.Visibility = password ? Visibility.Visible : Visibility.Collapsed;
            secret.Header = password ? "Password" : "Token";
            hint.Visibility = password ? Visibility.Collapsed : Visibility.Visible;
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
        panel.Children.Add(host);
        panel.Children.Add(kind);
        panel.Children.Add(user);
        panel.Children.Add(secret);
        panel.Children.Add(hint);
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            Title = "Add account",
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                AppServices.Accounts.Add(host.Text, kind.SelectedIndex == 1 ? AccountKind.Password : AccountKind.Token, user.Text, secret.Password);
            }
            catch (ArgumentException ex)
            {
                args.Cancel = true;
                error.Message = ex.Message.Split(" (Parameter")[0];
                error.IsOpen = true;
            }
        };

        await DialogService.ShowAsync(dialog, this);
    }
}
