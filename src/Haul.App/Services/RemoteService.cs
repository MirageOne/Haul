using Haul.Core.Archives;
using Haul.Core.Remote;

namespace Haul.Services;

/// <summary>Keeps the remote-control server in step with Settings.</summary>
public static class RemoteService
{
    private static readonly SemaphoreSlim Gate = new(1);
    private static RemoteControl? _remote;

    /// <summary>Why it couldn't start (e.g. the port is taken), or null.</summary>
    public static string? Error { get; private set; }

    /// <summary>The port it's listening on, or null when off.</summary>
    public static int? Port => _remote?.Port;

    /// <summary>Raised (on any thread) when it starts, stops or fails to start.</summary>
    public static event EventHandler? StatusChanged;

    /// <summary>The access key, or "" before one was made.</summary>
    public static string Key => Secret.Unprotect(AppServices.Settings.Current.RemoteKeyProtected) ?? "";

    public static void Initialize(Action<string> addLinks)
    {
        _remote = new RemoteControl(AppServices.Downloads, () => AppServices.Settings.Current, addLinks,
            kbps => AppServices.Settings.Update(s => s.SpeedLimitKBps = kbps));
        AppServices.Settings.Changed += (_, _) => _ = ApplyAsync();
        _ = ApplyAsync();
    }

    /// <summary>Makes a key if there's none (or it can't be read), or a new one when asked.</summary>
    public static void MakeKey(bool replace = false)
    {
        if (replace || Key.Length == 0)
        {
            AppServices.Settings.Update(s => s.RemoteKeyProtected = Secret.Protect(RemoteControl.NewKey()));
        }
    }

    private static async Task ApplyAsync()
    {
        if (_remote is null)
        {
            return;
        }

        await Gate.WaitAsync();
        try
        {
            var settings = AppServices.Settings.Current; // read now, so the latest change wins
            var error = await _remote.ApplyAsync(settings.RemoteEnabled, settings.RemotePort, settings.RemoteAllowNetwork, Key);
            Error = error;
            StatusChanged?.Invoke(null, EventArgs.Empty);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static void Shutdown()
    {
        if (_remote is { } remote)
        {
            Task.Run(async () => await remote.DisposeAsync()).Wait(TimeSpan.FromSeconds(2));
        }
    }
}
