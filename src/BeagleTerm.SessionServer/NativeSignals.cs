using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Clears an INHERITED "ignore" disposition for SIGINT/SIGQUIT at daemon startup.
///
/// A shell that starts a background job sets SIGINT and SIGQUIT to SIG_IGN for it, and this
/// daemon is started in the background over SSH/WSL. Crucially, an IGNORED disposition survives
/// exec — unlike a handler, which is reset to the default — so every PTY child the daemon
/// spawned inherited "ignore SIGINT", and so did their children.
///
/// The symptom was Ctrl+C doing nothing in any remote terminal. It looked like a delivery
/// problem and was not: termios was correct (isig, echoctl, intr = ^C), the shell had a
/// controlling terminal and its children were in the foreground process group, and the ^C byte
/// reached the line discipline — it was echoed as "^C". Interactive bash re-enables SIGINT for
/// ITSELF, which is why the interrupt worked at an idle prompt, but POSIX has it pass SIG_IGN
/// through to the commands it runs, so `sleep 60` ignored the signal and survived. Confirmed by
/// exec'ing a shell with the dispositions reset: the same Ctrl+C interrupts it immediately.
///
/// Writing SIG_DFL is deliberate, rather than installing a no-op handler. .NET's
/// PosixSignalRegistration then installs a real handler for SIGINT, so the daemon still shuts
/// down gracefully — and a handler IS reset on exec, which is exactly what the children need.
/// Doing this after .NET installed its handler would undo that for good, for .NET installs it only
/// once. The first use of <see cref="Console"/> installs it as well as a registration does, so this
/// runs before either.
///
/// SIGPIPE is deliberately left alone: the runtime relies on ignoring it.
/// </summary>
internal static class NativeSignals
{
    private static readonly IntPtr SIG_DFL = IntPtr.Zero;

    private const int SIGINT = 2;
    private const int SIGQUIT = 3;

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr signal(int signum, IntPtr handler);

    internal static void ClearInheritedSignalIgnores()
    {
        if (OperatingSystem.IsWindows()) return;

        try
        {
            signal(SIGINT, SIG_DFL);
            signal(SIGQUIT, SIG_DFL);
        }
        catch (Exception ex)
        {
            // Never fatal. A daemon that cannot reset dispositions still serves; it just leaves
            // Ctrl+C broken in its terminals. Say so rather than refusing to start.
            ServerLog.Log($"could not reset inherited SIGINT/SIGQUIT disposition: {ex.Message}");
        }
    }
}
