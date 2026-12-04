using System.Reflection;
using Haul.Core.Browser;

namespace Haul.Services;

/// <summary>Keeps the browser bridge (extension + Click'n'Load, 127.0.0.1:9666) in step with Settings.</summary>
public static class BrowserService
{
    private static readonly SemaphoreSlim Gate = new(1);
    private static BrowserBridge? _bridge;

    /// <summary>Why it couldn't start (the port is taken), or null.</summary>
    public static string? Error { get; private set; }

    public static bool IsListening => _bridge?.ListeningPort is not null;

    /// <summary>Raised (on any thread) when it starts, stops or fails to start.</summary>
    public static event EventHandler? StatusChanged;

    /// <summary>Where "Install the extension" unpacks it.</summary>
    public static string ExtensionDirectory => Path.Combine(AppServices.DataDirectory, "BrowserExtension");

    public static void Initialize(Action<LinkDrop> addLinks, Func<string, string, Task<bool?>> approve)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "";
        _bridge = new BrowserBridge(() => AppServices.Settings.Current, addLinks, approve,
            browser => AppServices.Settings.Update(s =>
            {
                s.PairedBrowsers.RemoveAll(p => string.Equals(p.Origin, browser.Origin, StringComparison.OrdinalIgnoreCase));
                s.PairedBrowsers.Add(browser);
            }),
            version);
        AppServices.Settings.Changed += (_, _) => _ = ApplyAsync();
        _ = ApplyAsync();

        // An extension unpacked by an older Haul is brought up to date (the browser loads it on its next reload).
        if (Directory.Exists(ExtensionDirectory))
        {
            try
            {
                BrowserExtension.ExtractTo(ExtensionDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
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
            var enabled = AppServices.Settings.Current.BrowserIntegration;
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
        if (_bridge is { } bridge)
        {
            Task.Run(async () => await bridge.DisposeAsync()).Wait(TimeSpan.FromSeconds(2));
        }
    }
}
