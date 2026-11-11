using System.Globalization;
using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Resumes a program that suspended itself on Ctrl+Z in a terminal with no shell behind it.
///
/// <para>
/// A command run from the command bar is launched straight onto its PTY: it is the session leader,
/// and nothing in its session is its parent. Programs that implement Ctrl+Z themselves — Claude Code,
/// vim, emacs — read keys raw, so ^Z reaches them as a byte; they give the terminal back (leave raw
/// mode), install a SIGCONT handler and send SIGTSTP to their own process group, expecting the shell
/// to take over and `fg` them later. With no shell, that group is orphaned, and Linux DISCARDS a
/// job-control stop sent to an orphaned group. So the program never stops: it sleeps in its
/// suspended state waiting for a SIGCONT nobody will ever send. The terminal looks hung — Claude
/// Code printed its "suspended" line and then ignored every key until it was sent SIGCONT by hand.
/// </para>
///
/// <para>
/// The tell is the terminal mode. A program that was raw when the ^Z went in, and then puts the
/// terminal back into canonical mode, has handed the terminal to a shell that is not there; send it
/// SIGCONT until it takes the terminal back. One that uses ^Z as an ordinary key (undo) stays raw
/// and is never signalled. Catching SIGCONT is NOT a usable tell: Claude Code's runtime catches it
/// from startup (measured). Ctrl+Z in a shell-less terminal therefore becomes a redraw, which is
/// all it can be: there is nothing to suspend into.
/// </para>
///
/// <para>
/// Shells are unaffected: a shell's job is in a group the shell parents, so it really stops and the
/// shell resumes it, and the shell is never what is in raw mode when its job is the one reading.
/// Linux only — it reads <c>/proc</c>, and the signal number and termios layout are Linux's.
/// </para>
/// </summary>
internal static class ShelllessSuspend
{
    private const byte CtrlZ = 0x1A;
    private const int LinuxSigCont = 18;

    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);
    // The program releases the terminal a moment BEFORE it registers its resume and stops itself; a
    // SIGCONT in that gap is lost, so wait for the release to settle and repeat while it persists.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan Resend = TimeSpan.FromMilliseconds(500);
    private const int MaxSends = 4;

    /// <summary>Call with the input BEFORE it is written, so the "before" sample predates the key.</summary>
    public static void WatchIfSuspendKey(int pid, ReadOnlySpan<byte> input, string label)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0 || input.IndexOf(CtrlZ) < 0) return;
        if (!LeadsOwnSession(pid) || IsCanonical(pid) is not false) return;
        _ = Task.Run(() => WatchAsync(pid, label));
    }

    private static async Task WatchAsync(int pid, string label)
    {
        try
        {
            var deadline = DateTime.UtcNow + Window;
            DateTime? releasedAt = null, sentAt = null;
            var sends = 0;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(Poll).ConfigureAwait(false);
                if (!LeadsOwnSession(pid)) return; // exited, or the pid moved on
                var canonical = IsCanonical(pid);
                if (canonical is null) return;
                var now = DateTime.UtcNow;

                if (canonical == false)
                {
                    if (sends > 0)
                    {
                        ServerLog.Log($"{label}: suspended itself with no shell to resume it; resumed with SIGCONT");
                        return;
                    }
                    releasedAt = null;
                    continue;
                }

                releasedAt ??= now;
                var due = sentAt is null ? now - releasedAt >= Settle : now - sentAt >= Resend;
                if (!due || sends >= MaxSends) continue;

                // The session leader's pid is its group's id: resume the whole group, as fg would.
                if (kill(-pid, LinuxSigCont) != 0) kill(pid, LinuxSigCont);
                sentAt = now;
                sends++;
            }
            if (sends > 0)
                ServerLog.Log($"{label}: sent SIGCONT {sends}x after a shell-less Ctrl+Z; the terminal is still not raw");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{label}: suspend watch failed: {ex.Message}");
        }
    }

    private static bool LeadsOwnSession(int pid)
    {
        try { return LeadsOwnSession(pid, File.ReadAllText($"/proc/{pid}/stat")); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// <c>/proc/&lt;pid&gt;/stat</c> is <c>pid (comm) state ppid pgrp session …</c>, where comm may hold
    /// spaces and parentheses, so fields are counted from the LAST ')'. True when the process is its
    /// own group and session — what a program launched straight onto a PTY is.
    /// </summary>
    internal static bool LeadsOwnSession(int pid, string stat)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0) return false;
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // [0]=state [1]=ppid [2]=pgrp [3]=session
        return fields.Length >= 4
            && int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pgrp)
            && int.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var session)
            && pgrp == pid && session == pid;
    }

    // Linux termios: c_iflag, c_oflag, c_cflag, c_lflag (uint each), c_line, c_cc[32], speeds.
    private const int LflagOffset = 12;
    private const uint ICANON = 0x2;
    private const int O_RDONLY = 0, O_NOCTTY = 0x100, O_NONBLOCK = 0x800, O_CLOEXEC = 0x80000;

    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);
    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int tcgetattr(int fd, byte[] termios);

    /// <summary>
    /// Whether the program's terminal is in canonical mode, read through its own stdin. Null when it
    /// cannot be read. O_NOCTTY so the daemon never acquires the terminal; O_CLOEXEC so the descriptor
    /// can never leak into a PTY child forked meanwhile.
    /// </summary>
    private static bool? IsCanonical(int pid)
    {
        var fd = open($"/proc/{pid}/fd/0", O_RDONLY | O_NOCTTY | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0) return null;
        try
        {
            var termios = new byte[64];
            if (tcgetattr(fd, termios) != 0) return null;
            return (BitConverter.ToUInt32(termios, LflagOffset) & ICANON) != 0;
        }
        finally { close(fd); }
    }
}
