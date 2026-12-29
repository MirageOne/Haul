using System.Reflection;
using Haul.Core.Browser;

namespace Haul.Services;

/// <summary>
/// Browser integration: the Haul extension talks to Haul through native messaging (Haul registers itself with the
/// browsers for this Windows user, and answers on its own pipe); Click'n'Load buttons use 127.0.0.1:9666, when on.
/// </summary>
public static class BrowserService
{
    private static readonly SemaphoreSlim Gate = new(1);
    private static BrowserBridge? _bridge;
    private static BridgePipeServer? _pipe;

    /// <summary>Why Click'n'Load couldn't start (the port is taken), or null.</summary>
    public static string? Error { get; private set; }

    /// <summary>Whether Click'n'Load is listening.</summary>
    public static bool IsListening => _bridge?.ListeningPort is not null;

    /// <summary>Why Haul couldn't register itself with the browsers, or null.</summary>
    public static string? RegistrationError { get; private set; }

    /// <summary>Raised (on any thread) when Click'n'Load starts, stops or fails to start.</summary>
    public static event EventHandler? StatusChanged;

    /// <summary>Where "Install the extension" unpacks it for Edge, Chrome and other Chromium browsers.</summary>
    public static string ExtensionDirectory => AppServices.ExtensionDirectory("BrowserExtension");

    /// <summary>Where it unpacks the Firefox copy.</summary>
    public static string FirefoxExtensionDirectory => AppServices.ExtensionDirectory("BrowserExtension-Firefox");

    /// <param name="addLinks">Adds links to the link grabber (any thread).</param>
    /// <param name="taken">Hears the name of each download taken over from a browser, and which browser (any thread).</param>
    public static void Initialize(Action<LinkDrop> addLinks, Action<string, string> taken)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "";
        var takeover = new BrowserTakeover(AppServices.Http, AppServices.Downloads);
        takeover.Taken += taken;
        var requests = new BrowserRequests(() => AppServices.Settings.Current, addLinks, version, takeover.TakeAsync);
        _pipe = new BridgePipeServer(BridgePipe.Name, requests.HandleAsync);
        _pipe.Start();

        _bridge = new BrowserBridge(addLinks);
        AppServices.Settings.Changed += (_, _) => _ = ApplyAsync();
        _ = ApplyAsync();

        _ = Task.Run(() =>
        {
            // Every start, so the browsers find this copy of Haul wherever it is.
            try
            {
                if (Environment.ProcessPath is { } exe)
                {
                    NativeHostRegistration.Register(exe, Path.Combine(AppServices.DataDirectory, "native-messaging"));
                }
                RegistrationError = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                RegistrationError = ex.Message;
            }

            // An extension unpacked by an older Haul is brought up to date (the browser loads it on its next reload).
            foreach (var (directory, family) in new[] { (ExtensionDirectory, BrowserFamily.Chromium), (FirefoxExtensionDirectory, BrowserFamily.Firefox) })
            {
                if (Directory.Exists(directory))
                {
                    try
                    {
                        BrowserExtension.ExtractTo(directory, family);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            StatusChanged?.Invoke(null, EventArgs.Empty);
        });
    }

    private static async Task ApplyAsync()
    {
        if (_bridge is null)
        {
            return;
        }

        await Gate.WaitAsync();
        try
        {
            // Tried again on every settings change, so closing the program that held the port and saving works.
            var enabled = AppServices.Settings.Current.ClickNLoad;
            var error = await _bridge.ApplyAsync(enabled);
            Error = enabled ? error : null;
            StatusChanged?.Invoke(null, EventArgs.Empty);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static void Shutdown()
    {
        Task.Run(async () =>
        {
            if (_bridge is { } bridge)
            {
                await bridge.DisposeAsync();
            }
            if (_pipe is { } pipe)
            {
                await pipe.DisposeAsync();
            }
        }).Wait(TimeSpan.FromSeconds(2));
    }
}
