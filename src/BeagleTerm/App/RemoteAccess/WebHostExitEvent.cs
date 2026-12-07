using System.Diagnostics;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// How a running web host (<c>beagle-web</c>) is asked to stop on Windows, where there is no SIGTERM and a
/// console app started with no window has no Ctrl+C to receive: a named event keyed on its pid,
/// <c>Local\beagle-web.&lt;pid&gt;.Exit</c>, which the host creates at start and answers by stopping exactly as
/// SIGTERM does on Unix (it releases web.lock, removes web.json, closes the device sockets). Keyed on the pid
/// rather than the instance because every caller that wants it stopped already knows the pid — web.json,
/// or the installer's process list — and none of them can read another process's BEAGLETERM_INSTANCE.
/// <para>
/// <c>Local\</c> is per session; the same object is reachable from another of the user's sessions as
/// <c>Session\&lt;id&gt;\beagle-web.&lt;pid&gt;.Exit</c> (a deploy over ssh runs in session 0). Mirrored by
/// tools/beaglectl/web_windows.go (<c>webExitEventName</c>) and scripts/windows-appdir-processes.ps1
/// (<c>Get-WebExitEventName</c>): change the three together.
/// </para>
/// </summary>
internal static class WebHostExitEvent
{
    public static string EventName(int pid) => $"Local\\beagle-web.{pid}.Exit";

    public static string SessionEventName(int sessionId, int pid) => $"Session\\{sessionId}\\beagle-web.{pid}.Exit";

    /// <summary>
    /// Creates this process's exit event and calls <paramref name="onExit"/> once when it is set. Null on
    /// anything but Windows (SIGTERM is the stop there). Dispose to stop listening.
    /// </summary>
    public static IDisposable? Listen(Action onExit)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var handle = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(Environment.ProcessId));
        var registration = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => onExit(), null,
            Timeout.Infinite, executeOnlyOnce: true);
        return new Listening(handle, registration);
    }

    /// <summary>
    /// Sets the exit event of web host <paramref name="pid"/>, from whatever session this runs in. False when
    /// it has none — not running, not a web host, or a build from before the event existed — and the caller
    /// falls back to a kill.
    /// </summary>
    public static bool Request(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        int target, self;
        try
        {
            using var p = Process.GetProcessById(pid);
            target = p.SessionId;
            using var me = Process.GetCurrentProcess();
            self = me.SessionId;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        var name = target == self ? EventName(pid) : SessionEventName(target, pid);
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var handle)) return false;
            using (handle) return handle.Set();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    private sealed class Listening(EventWaitHandle handle, RegisteredWaitHandle registration) : IDisposable
    {
        public void Dispose()
        {
            registration.Unregister(null);
            handle.Dispose();
        }
    }
}
