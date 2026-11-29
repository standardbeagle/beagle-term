using System.Runtime.InteropServices;

namespace BeagleTerm.Utilities;

/// <summary>
/// Sending a signal to a Unix process — the one libc <c>kill</c> binding. The daemon had three
/// private copies, and the process service had none, so its "graceful" stop on Unix was
/// <c>CloseMainWindow</c> (a no-op without a window) followed by SIGKILL: no program was ever
/// given the chance to shut down cleanly.
/// </summary>
public static class UnixSignal
{
    // The same on Linux and macOS (unlike SIGCONT/SIGSTOP, which callers name per platform).
    public const int SIGKILL = 9;
    public const int SIGTERM = 15;

    /// <summary>
    /// <c>kill(pid, signal)</c>; a negative <paramref name="pid"/> names a process group.
    /// False on failure (no such process, not permitted) and always on Windows.
    /// </summary>
    public static bool Send(int pid, int signal)
        => !OperatingSystem.IsWindows() && kill(pid, signal) == 0;

    /// <summary>Signals the process group led by <paramref name="pid"/>, else the process alone.</summary>
    public static bool SendToGroupOrProcess(int pid, int signal)
        => Send(-pid, signal) || Send(pid, signal);

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);
}
