using System.Runtime.InteropServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// Whether this Windows session's screen is locked. The window stays "shown" behind the lock screen, for Windows and for
/// WebView2 alike, so without this the page draws all night for nobody. Windows tells a window that asked
/// (<see cref="Follow"/>) of each change; how it is when we start has to be read (<see cref="Read"/>), because an app that
/// an update started again behind the lock screen is told nothing until it is unlocked.
/// </summary>
internal static class SessionLock
{
    internal const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const int WTS_SESSION_LOCK = 7, WTS_SESSION_UNLOCK = 8;
    private const int WTS_CURRENT_SESSION = -1, WTSSessionInfoEx = 25, NOTIFY_FOR_THIS_SESSION = 0;

    /// <summary>What a session message says: locked, unlocked, or null for one about something else (a logon, a remote connect).</summary>
    internal static bool? Change(nint wParam) => wParam switch
    {
        WTS_SESSION_LOCK => true,
        WTS_SESSION_UNLOCK => false,
        _ => null,
    };

    /// <summary>Has Windows send <paramref name="hwnd"/> the session's changes. False when it will not.</summary>
    internal static bool Follow(nint hwnd) => WTSRegisterSessionNotification(hwnd, NOTIFY_FOR_THIS_SESSION);

    internal static void Unfollow(nint hwnd) => WTSUnRegisterSessionNotification(hwnd);

    /// <summary>Whether it is locked now; null when Windows does not say.</summary>
    internal static bool? Read()
    {
        if (!WTSQuerySessionInformation(0, WTS_CURRENT_SESSION, WTSSessionInfoEx, out var buffer, out var bytes)) return null;
        try { return Decode(buffer, bytes); }
        finally { WTSFreeMemory(buffer); }
    }

    /// <summary>
    /// WTSINFOEXW: the level, then (aligned to 8) the session's id, its connect state and its flags: 0 locked, 1 unlocked,
    /// -1 not known.
    /// </summary>
    internal static bool? Decode(nint buffer, int bytes)
    {
        if (buffer == 0 || bytes < 20 || Marshal.ReadInt32(buffer) != 1) return null;
        return Marshal.ReadInt32(buffer, 16) switch { 0 => true, 1 => false, _ => null };
    }

    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSRegisterSessionNotification(nint hwnd, int flags);
    [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(nint hwnd);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(nint server, int session, int infoClass, out nint buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint memory);
}
