using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Haul.Services;

/// <summary>
/// Keeps Windows from going to sleep on its own while Haul works (the screen may still turn off), and puts
/// the PC to sleep, hibernates or shuts it down on request.
/// </summary>
public static partial class PowerService
{
    private const int PowerRequestSystemRequired = 1;
    private const uint PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 0x1;

    private static readonly Lock Gate = new();
    private static IntPtr _request;
    private static IntPtr _reason;
    private static bool _active;

    /// <summary>Whether Haul is currently keeping the PC awake.</summary>
    public static bool IsKeepingAwake
    {
        get
        {
            lock (Gate)
            {
                return _active;
            }
        }
    }

    /// <summary>Turns the "system required" power request on or off. It shows in "powercfg /requests".</summary>
    public static void KeepAwake(bool on)
    {
        lock (Gate)
        {
            if (on == _active)
            {
                return;
            }

            if (_request == IntPtr.Zero)
            {
                // The reason string must stay allocated for as long as the request exists.
                _reason = Marshal.StringToHGlobalUni("Haul is downloading files");
                var context = new ReasonContext
                {
                    Version = PowerRequestContextVersion,
                    Flags = PowerRequestContextSimpleString,
                    SimpleReasonString = _reason,
                };
                _request = PowerCreateRequest(ref context);
                if (_request == IntPtr.Zero || _request == new IntPtr(-1))
                {
                    _request = IntPtr.Zero;
                    return;
                }
            }

            _active = on
                ? PowerSetRequest(_request, PowerRequestSystemRequired)
                : !PowerClearRequest(_request, PowerRequestSystemRequired);
        }
    }

    public static bool CanSleep => Try(IsPwrSuspendAllowed);

    public static bool CanHibernate => Try(IsPwrHibernateAllowed);

    public static bool Sleep() => SetSuspendState(hibernate: false, force: false, disableWakeEvent: false);

    public static bool Hibernate() => SetSuspendState(hibernate: true, force: false, disableWakeEvent: false);

    /// <summary>Asks Windows to shut down. Apps with unsaved work can still hold it up, as with the Start menu.</summary>
    public static void ShutDown() =>
        Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false });

    private static bool Try(Func<bool> check)
    {
        try
        {
            return check();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public IntPtr SimpleReasonString;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(IntPtr request, int type);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool force,
        [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool IsPwrSuspendAllowed();

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool IsPwrHibernateAllowed();
}
