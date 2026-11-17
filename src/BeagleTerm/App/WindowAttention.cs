using System.Runtime.InteropServices;

namespace BeagleTerm.App;

/// <summary>
/// OS-level "an agent needs you" signalling: the taskbar button flashes and a tray notification
/// is raised.
///
/// <para>
/// This is the half of the indicator the web layer cannot reach. A flashing tab only helps a
/// user who is looking at the window; an agent that stops on a permission prompt while the user
/// is in another application is invisible work that never resumes, which is the same failure the
/// detached-desktop handling exists to prevent — just outside the window instead of inside it.
/// </para>
///
/// <para>
/// Suppressed while the window is focused. The tab flasher already covers "focused, wrong tab",
/// and a toast about a window you are looking at is noise that teaches the user to ignore the
/// next one. The decision is made HERE rather than in the caller because only the host knows the
/// real window state at the moment of delivery — the frontend's view of focus is a stale copy by
/// the time the message arrives.
/// </para>
///
/// <para>
/// Windows-only in effect. <c>FlashWindowEx</c> is user32, and there is no portable equivalent;
/// on Linux/macOS the flash silently does nothing while the notification still fires, so the
/// feature degrades rather than breaking the app. Every native call is wrapped — a window
/// manager that refuses the request must never take the GUI down with it.
/// </para>
/// </summary>
public sealed class WindowAttention
{
    private readonly Func<nint> _handle;
    private readonly Action<string, string> _notify;
    private volatile bool _flashing;
    private int _notifying;

    /// <param name="handle">
    /// The window's HWND, or zero before the window exists. It must be a CACHED value: Photino's
    /// <c>WindowHandle</c> getter marshals to the UI thread and blocks until it answers, and this
    /// class is called from the inbound message pump. That getter is how a UI thread busy for 31.8s
    /// (Photino's console logging, see <see cref="PhotinoLogging"/>) held every message behind an
    /// <c>attention:request</c> for the same 31.8s. <c>FlashWindowEx</c> itself takes an HWND from
    /// any thread.
    /// </param>
    /// <param name="notify">Raises the OS notification. May block on the UI thread; always run off the caller's.</param>
    public WindowAttention(Func<nint> handle, Action<string, string> notify)
    {
        _handle = handle;
        _notify = notify;
    }

    /// <summary>
    /// Tracks the window's focus so the OS signals can be suppressed while the user is already
    /// here. Set from Photino's focus events in <see cref="AppHost"/>.
    /// </summary>
    public bool WindowFocused
    {
        get => _focused;
        set => _focused = value;
    }

    // Written on the UI thread (focus events), read on the inbound pump.
    private volatile bool _focused = true;

    /// <summary>Raises the OS-level signals. No-op when the window already has focus.</summary>
    public void Request(string title, string body)
    {
        if (WindowFocused) return;

        StartFlashing();

        // SendNotification marshals onto the UI thread and blocks its caller until that thread
        // runs it. The caller is the inbound message pump, so waiting here would hold every
        // message behind it for as long as the UI thread is busy. Fire and forget — and at most one
        // in flight: against a wedged UI thread each request would otherwise park a pool thread
        // for as long as the wedge lasts, and the user needs one toast, not a queue of them.
        if (Interlocked.CompareExchange(ref _notifying, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                _notify(title, body);
            }
            catch (Exception ex)
            {
                // A desktop with no notification daemon (or a user who denied the permission) is a
                // normal state, not an error worth surfacing — the taskbar flash still stands.
                DiagnosticLog.Log($"Attention notification failed: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _notifying, 0);
            }
        });
    }

    /// <summary>Stops the flashing. Safe to call when nothing is flashing.</summary>
    public void Clear()
    {
        if (!_flashing) return;
        _flashing = false;

        if (!OperatingSystem.IsWindows()) return;
        TryFlash(FLASHW_STOP, 0);
    }

    /// <summary>
    /// Called when the user focuses the window: the signal has been received, so it stops. Doing
    /// this on focus rather than only on answer means the indicator never outlives its purpose.
    /// </summary>
    public void NoteFocused()
    {
        WindowFocused = true;
        Clear();
    }

    private void StartFlashing()
    {
        if (!OperatingSystem.IsWindows()) return;

        // FLASHW_TIMERNOFG = flash until the window comes to the foreground, then stop by itself.
        // The explicit Clear() path still matters for the case where the prompt is answered from
        // another window, or the agent gives up, without the user ever focusing this one.
        if (TryFlash(FLASHW_TRAY | FLASHW_TIMERNOFG, uint.MaxValue))
            _flashing = true;
    }

    private bool TryFlash(uint flags, uint count)
    {
        try
        {
            var handle = _handle();
            if (handle == IntPtr.Zero) return false;

            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = handle,
                dwFlags = flags,
                uCount = count,
                dwTimeout = 0
            };
            FlashWindowEx(ref info);
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"FlashWindowEx failed: {ex.Message}");
            return false;
        }
    }

    private const uint FLASHW_STOP = 0;
    private const uint FLASHW_TRAY = 0x00000002;
    private const uint FLASHW_TIMERNOFG = 0x0000000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);
}
