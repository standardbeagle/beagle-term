using System.Diagnostics;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Ends a PTY or pipe child for certain: the polite signal first, then, if it is still there after
/// a grace, a kill it cannot ignore.
///
/// <para>
/// <see cref="IPtyConnection.Kill"/> is only polite on Linux — Porta.Pty sends SIGHUP and nothing
/// else — so a program that ignores SIGHUP (nohup, a <c>trap '' HUP</c>, a daemonising tool, a
/// wedged process in uninterruptible-then-ignoring state) survived <c>process.kill</c> and
/// <c>session.close</c>: the RPC answered "killed", the tile went away, and the process ran on
/// with nothing left that could reach it. Windows and macOS already end the child hard
/// (TerminateProcess; SIGHUP then SIGKILL), and a pipes child is killed with its tree, so the
/// escalation is a no-op there.
/// </para>
/// <para>
/// On Linux it ends the terminal, not only its leader: what that takes, and what it must leave running, is
/// <see cref="TerminalSession"/>'s.
/// </para>
/// </summary>
internal static class PtyTermination
{
    public enum Outcome
    {
        /// <summary>It is gone (it was already, or the polite kill was enough).</summary>
        Exited,
        /// <summary>It ignored the polite kill and was killed hard.</summary>
        Forced,
        /// <summary>Not even the hard kill was confirmed within the wait.</summary>
        Unconfirmed,
    }

    /// <summary>How long a hung-up shell has before its foreground job is hung up as well.</summary>
    private static readonly TimeSpan ForegroundAfter = TimeSpan.FromMilliseconds(250);

    /// <param name="hardKill">Test seam; defaults to <see cref="HardKillOwnChild"/>.</param>
    /// <param name="softGraceExpired">
    /// Test seam: called once when the polite kill was not enough, before anything is killed hard, so a test can record
    /// what was still running and why (a close that should have been polite, but was forced, is otherwise undiagnosable).
    /// </param>
    /// <param name="rethrowRefusedKill">
    /// A strict stop (<c>sm.stop</c>) reports a refused polite kill to its caller rather than
    /// pressing on; best-effort teardown (dispose, <c>process.kill</c>) escalates instead.
    /// </param>
    public static Outcome Terminate(IPtyConnection connection, TimeSpan softGrace, TimeSpan hardWait,
        Func<int, bool>? hardKill = null, bool rethrowRefusedKill = false, Action? softGraceExpired = null)
    {
        // Windows: the provider's Kill ends the shell and nothing under it — measured, a `ping -t`
        // started from the shell outlived it — so closing a terminal orphaned whatever ran in it.
        // Its kill is already a hard one, so ending everything first is no harsher.
        if (OperatingSystem.IsWindows()) EndJobOnWindows(connection, softGrace);

        var session = TerminalSession.Of(connection);
        try { session?.Freeze(); return Terminate(connection, session, softGrace, hardWait, hardKill, rethrowRefusedKill, softGraceExpired); }
        finally { session?.Thaw(); }
    }

    private static Outcome Terminate(IPtyConnection connection, TerminalSession? session, TimeSpan softGrace, TimeSpan hardWait,
        Func<int, bool>? hardKill, bool rethrowRefusedKill, Action? softGraceExpired)
    {
        // Everything in the foreground is told while it is stopped; a job-control parent is left to wait for its job,
        // the terminal's own program, and gets the kill below when that has ended.
        session?.HangUp();
        if (session is { UnderJobParent: true })
        {
            session.Thaw();
            if (!WaitForSoftExit(() => session.OwnProgramEnded, session, softGrace))
                return KillHard(connection, session, softGrace, hardWait, hardKill, softGraceExpired);
        }

        // Kill first even if it may have exited: a provider whose exit is not yet observed still
        // needs the signal, and killing an exited child is answered by the catch below.
        try { connection.Kill(); }
        // A job-control parent ends by itself once its job has, so its exit may be a moment from being reported.
        catch (Exception) when (connection.WaitForExit(session is { UnderJobParent: true } ? 1000 : 0)) { session?.HangUpLateChildren(); return Outcome.Exited; }
        catch (Exception) when (rethrowRefusedKill) { throw; }
        catch (Exception ex) { ServerLog.Log($"pty terminate: polite kill failed: {ex.GetType().Name}: {ex.Message}"); }

        session?.Thaw();

        if (session is null ? connection.WaitForExit(ToMs(softGrace)) : WaitForSoftExit(() => connection.WaitForExit(0), session, softGrace))
        {
            session?.HangUpLateChildren();
            return Outcome.Exited;
        }
        return KillHard(connection, session, softGrace, hardWait, hardKill, softGraceExpired);
    }

    private static Outcome KillHard(IPtyConnection connection, TerminalSession? session, TimeSpan softGrace, TimeSpan hardWait,
        Func<int, bool>? hardKill, Action? softGraceExpired)
    {
        softGraceExpired?.Invoke();
        int pid;
        try { pid = connection.Pid; }
        catch (Exception) { pid = 0; }
        var signalled = false;
        if (session is not null && hardKill is null) signalled = session.KillHard();
        else if (connection is PtyHost.HostPtyConnection inHost)
        {
            // Not this daemon's child: the PTY host, its parent, ends it hard.
            try { signalled = inHost.KillAsync(entireProcessTree: true, grace: TimeSpan.Zero).Wait(ToMs(hardWait)); }
            catch (Exception ex) { ServerLog.Log($"pty terminate: the PTY host's hard kill of {pid} failed: {ex.GetType().Name}"); }
        }
        else if (pid > 0)
        {
            try { signalled = (hardKill ?? HardKillOwnChild)(pid); }
            catch (Exception ex) { ServerLog.Log($"pty terminate: hard kill of {pid} failed: {ex.GetType().Name}: {ex.Message}"); }
        }
        // Not signalled (not Linux, where the polite kill is already the hard one; or not our
        // child): the rest of the budget is still the caller's wait for a slow exit to land.
        if (signalled)
            ServerLog.Log($"pty terminate: pid {pid} ignored the polite kill for {softGrace.TotalSeconds:0.#}s; killed it hard");
        if (!connection.WaitForExit(ToMs(hardWait))) return Outcome.Unconfirmed;
        return signalled ? Outcome.Forced : Outcome.Exited;
    }

    private static bool WaitForSoftExit(Func<bool> ended, TerminalSession session, TimeSpan grace)
    {
        if (grace <= ForegroundAfter) return SpinWait.SpinUntil(ended, grace);
        if (SpinWait.SpinUntil(ended, ForegroundAfter)) return true;
        session.HangUpForeground();
        return SpinWait.SpinUntil(ended, grace - ForegroundAfter);
    }

    private static int ToMs(TimeSpan t) => (int)Math.Clamp(t.TotalMilliseconds, 0, int.MaxValue);

    /// <summary>
    /// Ends everything in the terminal's job object. Each terminal has its own: its program is put in it before its
    /// first instruction, whatever that starts is born in it, and nothing can leave it, so the job is exactly the
    /// terminal — no pid is named, and a program whose parent has exited is still in it. Walking parent ids
    /// (<see cref="KillTreeOnWindows"/>) missed that one, and did nothing for a terminal the PTY host holds, whose parent
    /// is the host: its shell was ended, and its program only if the soft grace ran out before the host told the exit,
    /// which it does 2 s later. <c>process.kill</c> waits those same 2 s, so there it was chance.
    /// </summary>
    private static void EndJobOnWindows(IPtyConnection connection, TimeSpan budget)
    {
        try
        {
            if (connection.KillAsync(entireProcessTree: true, grace: TimeSpan.Zero).Wait(ToMs(budget)))
            {
                // Windows refuses the kill that follows for a process that is still on its way out.
                if (connection is not PtyHost.HostPtyConnection) connection.WaitForExit(ToMs(budget));
                return;
            }
            ServerLog.Log("pty terminate: the terminal's job was not confirmed ended in time");
        }
        catch (Exception ex) { ServerLog.Log($"pty terminate: ending the terminal's job failed: {ex.GetBaseException().GetType().Name}"); }
        KillTreeOnWindows(connection);
    }

    /// <summary>
    /// The fallback when the job could not be ended: ends the shell's descendants, then the shell — only when the pid is
    /// still THIS process's child, the same guard <see cref="HardKillOwnChild"/> keeps on Linux. The connection has not
    /// reported the exit, so its own pid cannot have been reused; the parent check is what keeps
    /// anything else (a test double's made-up pid) from ever reaching a real process tree. Best
    /// effort: whatever this misses, the provider's Kill below still ends the shell.
    /// </summary>
    private static void KillTreeOnWindows(IPtyConnection connection)
    {
        int pid;
        try { pid = connection.Pid; }
        catch (Exception) { return; }
        if (pid <= 0 || WindowsParentOf(pid) != Environment.ProcessId) return;
        try
        {
            using var shell = Process.GetProcessById(pid);
            shell.Kill(entireProcessTree: true);
        }
        catch (ArgumentException) { /* already gone */ }
        catch (Exception ex) { ServerLog.Log($"pty terminate: tree kill of {pid} failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>The parent pid of <paramref name="pid"/> on Windows, or -1.</summary>
    internal static int WindowsParentOf(int pid)
    {
        if (!OperatingSystem.IsWindows()) return -1;
        try
        {
            using var process = Process.GetProcessById(pid);
            var info = new ProcessBasicInformation();
            var status = NtQueryInformationProcess(process.Handle, 0, ref info,
                System.Runtime.InteropServices.Marshal.SizeOf<ProcessBasicInformation>(), out _);
            return status == 0 ? (int)info.InheritedFromUniqueProcessId : -1;
        }
        catch (Exception) { return -1; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass,
        ref ProcessBasicInformation processInformation, int processInformationLength, out int returnLength);

    /// <summary>
    /// SIGKILLs <paramref name="pid"/> and its descendants — on Linux only, and only when it is
    /// still THIS daemon's child. The connection has not reported the exit, so the child has not
    /// been reaped and the pid cannot have been reused; the parent check is the second guard,
    /// against anything that hands a stale or foreign pid here (a test double's made-up pid must
    /// never reach a real process). Elsewhere the polite kill is already the hard one.
    /// </summary>
    /// <returns>Whether a kill was sent.</returns>
    internal static bool HardKillOwnChild(int pid)
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (ParentOf(pid) != Environment.ProcessId) return false;
        using var process = Process.GetProcessById(pid);
        process.Kill(entireProcessTree: true);
        return true;
    }

    /// <summary>The parent pid from <c>/proc/&lt;pid&gt;/stat</c>, or -1.</summary>
    private static int ParentOf(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            // "pid (comm) state ppid ..." — comm may contain spaces and parens; ppid follows the
            // LAST ')' and the one-letter state.
            var close = stat.LastIndexOf(')');
            if (close < 0) return -1;
            var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 1 && int.TryParse(fields[1], out var ppid) ? ppid : -1;
        }
        catch (Exception) { return -1; }
    }
}
