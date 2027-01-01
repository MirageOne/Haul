using Haul.Core.Downloads;
using Haul.Core.Links;
using Haul.Core.Util;
using Haul.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Windows.System;

namespace Haul.Views;

/// <summary>
/// Haul's browser window, for sites that want a person on the page: a countdown, a robot check, a Download button.
/// The user does all of that here, and when the page starts a download Haul takes it over with this window's
/// cookies for the site. Haul never answers a check itself; when it can't carry the download on (the site only
/// sends the file to this window), the window downloads it itself, into Haul's download folder.
/// </summary>
public sealed partial class BrowserWindow : Window
{
    private static Task<CoreWebView2Environment>? _environment;

    private readonly WebView2 _web = new();
    private readonly TextBox _address = new() { PlaceholderText = "Address", VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _back = IconButton("", "Back");
    private readonly Button _forward = IconButton("", "Forward");
    private readonly Button _reload = IconButton("", "Reload");
    private readonly InfoBar _status = new() { IsOpen = false, Margin = new Thickness(12, 0, 12, 12) };
    private readonly Uri? _start;
    private readonly CoreWebView2NewWindowRequestedEventArgs? _opener;
    private readonly Windows.Foundation.Deferral? _openerDeferral;
    private Uri? _pendingWindow;

    /// <summary>Opens <paramref name="start"/>, or becomes the new window a page asked for (<paramref name="opener"/>).</summary>
    private BrowserWindow(Uri? start, CoreWebView2NewWindowRequestedEventArgs? opener = null)
    {
        _start = start;
        _opener = opener;
        _openerDeferral = opener?.GetDeferral();
        Title = "Haul browser";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Resize(new SizeInt32(1180, 860));
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();

        _back.Click += (_, _) => { if (_web.CoreWebView2?.CanGoBack == true) { _web.CoreWebView2.GoBack(); } };
        _forward.Click += (_, _) => { if (_web.CoreWebView2?.CanGoForward == true) { _web.CoreWebView2.GoForward(); } };
        _reload.Click += (_, _) => _web.CoreWebView2?.Reload();
        _back.IsEnabled = _forward.IsEnabled = false;
        _address.KeyDown += OnAddressKeyDown;

        var bar = new Grid { Padding = new Thickness(8, 8, 12, 8), ColumnSpacing = 4 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_forward, 1);
        Grid.SetColumn(_reload, 2);
        Grid.SetColumn(_address, 3);
        _address.Margin = new Thickness(8, 0, 0, 0);
        bar.Children.Add(_back);
        bar.Children.Add(_forward);
        bar.Children.Add(_reload);
        bar.Children.Add(_address);

        var hint = new TextBlock
        {
            Text = "Wait out any countdown, pass the site's check yourself and press its Download button: Haul takes the download over.",
            Margin = new Thickness(16, 0, 16, 8),
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(hint, 1);
        Grid.SetRow(_web, 2);
        Grid.SetRow(_status, 3);
        root.Children.Add(bar);
        root.Children.Add(hint);
        root.Children.Add(_web);
        root.Children.Add(_status);
        Content = root;

        _ = StartAsync();
    }

    /// <summary>Opens <paramref name="uri"/> in a new browser window.</summary>
    public static void Open(Uri uri)
    {
        var window = new BrowserWindow(uri);
        window.Activate();
    }

    private static Button IconButton(string glyph, string name)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Padding = new Thickness(10, 8, 10, 8),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        ToolTipService.SetToolTip(button, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        return button;
    }

    private async Task StartAsync()
    {
        try
        {
            // Its own profile, apart from the user's browsers: cookies, cache and sign-ins made here stay here.
            _environment ??= CoreWebView2Environment.CreateWithOptionsAsync(null,
                Path.Combine(AppServices.DataDirectory, "Browser"), new CoreWebView2EnvironmentOptions()).AsTask();
            await _web.EnsureCoreWebView2Async(await _environment);
        }
        catch (Exception ex)
        {
            _environment = null;
            _openerDeferral?.Complete();
            Show("The browser couldn't start",
                $"Haul's browser window needs the Microsoft Edge WebView2 Runtime, which Windows 11 includes. ({ex.Message})",
                InfoBarSeverity.Error);
            return;
        }

        var core = _web.CoreWebView2;
        core.Settings.IsStatusBarEnabled = true;
        core.Settings.AreDevToolsEnabled = false;
        core.DocumentTitleChanged += (_, _) => Title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "Haul browser" : core.DocumentTitle + " – Haul browser";
        core.SourceChanged += (_, _) => _address.Text = core.Source;
        core.HistoryChanged += (_, _) =>
        {
            _back.IsEnabled = core.CanGoBack;
            _forward.IsEnabled = core.CanGoForward;
        };
        core.NewWindowRequested += OnNewWindowRequested;
        core.DownloadStarting += OnDownloadStarting;
        if (_opener is not null)
        {
            // The page that asked keeps its link to this window (window.opener), as in a browser.
            _address.Text = _opener.Uri;
            _opener.NewWindow = core;
            _opener.Handled = true;
            _openerDeferral!.Complete();
        }
        else if (_start is not null)
        {
            Navigate(_start);
        }
    }

    private void Navigate(Uri uri)
    {
        _address.Text = uri.AbsoluteUri;
        _web.CoreWebView2?.Navigate(uri.AbsoluteUri);
    }

    private void OnAddressKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }
        e.Handled = true;
        var text = _address.Text.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            Navigate(uri);
            _web.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>
    /// A new window the user's click asked for opens, as in a browser: these sites open an ad on the first click, and
    /// some keep catching clicks until it opens, so blocking it would leave their buttons dead. A window the page
    /// tries to open on its own doesn't: the user sees where it wanted to go and can open it here.
    /// </summary>
    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (e.IsUserInitiated)
        {
            new BrowserWindow(null, e).Activate();
            return;
        }

        e.Handled = true;
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return;
        }
        _pendingWindow = uri;
        var open = new Button { Content = "Open here" };
        open.Click += (_, _) =>
        {
            if (_pendingWindow is { } target)
            {
                _status.IsOpen = false;
                Navigate(target);
            }
        };
        Show("The page wanted to open a new window", uri.Host, InfoBarSeverity.Informational, open);
    }

    private async void OnDownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var operation = e.DownloadOperation;
            var name = FileNames.Sanitize(Path.GetFileName(e.ResultFilePath) is { Length: > 0 } suggested ? suggested : "download");
            if (Uri.TryCreate(operation.Uri, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                var referrer = Uri.TryCreate(sender.Source, UriKind.Absolute, out var page) && page.Scheme is "http" or "https"
                    ? page.AbsoluteUri
                    : null;
                var cookies = (await sender.CookieManager.GetCookiesAsync(uri.AbsoluteUri))
                    .Select(c => new SessionCookie(c.Name, c.Value, c.Domain, c.Path, c.IsSecure,
                        c.IsSession ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)(c.Expires * 1000))))
                    .ToList();

                // Haul takes it over only if the address gives Haul the file too; otherwise this window keeps it.
                if (await ProbeAsync(uri, cookies, referrer) is { } probe)
                {
                    e.Cancel = true;
                    var request = new DownloadRequest(uri.AbsoluteUri)
                    {
                        FileName = name,
                        Size = probe.Size >= 0 ? probe.Size : operation.TotalBytesToReceive is > 0 and var total ? total : -1,
                        SupportsRanges = probe.SupportsRanges,
                        Cookies = cookies,
                        Referrer = referrer,
                    };
                    // One that failed before (its address ran out) carries on, and one Haul has isn't added twice.
                    // This window saved nothing itself, so a file that was just saved there is another one.
                    if (AppServices.Downloads.TakeOver(request) is null)
                    {
                        AppServices.Downloads.Add([request]);
                    }
                    var view = new Button { Content = "Show downloads" };
                    view.Click += (_, _) => { App.MainWindow?.ShowDownloads(); App.MainWindow?.BringToFront(); };
                    Show("Haul took the download over", name, InfoBarSeverity.Success, view);
                    return;
                }
            }

            KeepHere(e, name);
        }
        catch (Exception ex)
        {
            Show("Haul couldn't take that download over", ex.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>What Haul gets from the address with this window's cookies, or null when it isn't the file.</summary>
    private static async Task<ProbeResult?> ProbeAsync(Uri uri, IReadOnlyList<SessionCookie> cookies, string? referrer)
    {
        try
        {
            using var http = BrowserSession.CreateClient(cookies, referrer);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var probe = await LinkProbe.ProbeAsync(http, uri, timeout.Token);
            return probe.ContentType is { } type && type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ? null : probe;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The window downloads it itself, into Haul's download folder, and shows how far it is.</summary>
    private void KeepHere(CoreWebView2DownloadStartingEventArgs e, string name)
    {
        var directory = AppServices.Settings.Current.DownloadDirectory;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileNames.MakeUnique(directory, name));
        e.ResultFilePath = path;
        e.Handled = true;
        var operation = e.DownloadOperation;
        var file = Path.GetFileName(path);
        Show("Downloading in this window", $"{file}: the site only gives the file to this window, so keep it open until it's done.",
            InfoBarSeverity.Informational);
        operation.BytesReceivedChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            var total = operation.TotalBytesToReceive;
            _status.Message = total > 0
                ? $"{file}: {FileNames.FormatBytes(operation.BytesReceived)} of {FileNames.FormatBytes(total)}. Keep this window open until it's done."
                : $"{file}: {FileNames.FormatBytes(operation.BytesReceived)}. Keep this window open until it's done.";
        });
        operation.StateChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            switch (operation.State)
            {
                case CoreWebView2DownloadState.Completed:
                    var show = new Button { Content = "Show in folder" };
                    show.Click += (_, _) => ShellService.ShowInFolder(operation.ResultFilePath);
                    Show("Downloaded", Path.GetFileName(operation.ResultFilePath), InfoBarSeverity.Success, show);
                    break;
                case CoreWebView2DownloadState.Interrupted:
                    Show("The download stopped", $"{file}: {operation.InterruptReason}", InfoBarSeverity.Error);
                    break;
            }
        });
    }

    private void Show(string title, string message, InfoBarSeverity severity, Button? action = null)
    {
        _status.Title = title;
        _status.Message = message;
        _status.Severity = severity;
        _status.ActionButton = action;
        _status.IsOpen = true;
    }
}
