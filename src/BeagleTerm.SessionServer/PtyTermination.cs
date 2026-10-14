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

    /// <param name="hardKill">Test seam; defaults to <see cref="HardKillOwnChild"/>.</param>
    /// <param name="rethrowRefusedKill">
    /// A strict stop (<c>sm.stop</c>) reports a refused polite kill to its caller rather than
    /// pressing on; best-effort teardown (dispose, <c>process.kill</c>) escalates instead.
    /// </param>
    public static Outcome Terminate(IPtyConnection connection, TimeSpan softGrace, TimeSpan hardWait,
        Func<int, bool>? hardKill = null, bool rethrowRefusedKill = false)
    {
        // Kill first even if it may have exited: a provider whose exit is not yet observed still
        // needs the signal, and killing an exited child is answered by the catch below.
        try { connection.Kill(); }
        catch (Exception) when (connection.WaitForExit(0)) { return Outcome.Exited; }
        catch (Exception) when (rethrowRefusedKill) { throw; }
        catch (Exception ex) { ServerLog.Log($"pty terminate: polite kill failed: {ex.GetType().Name}: {ex.Message}"); }

        if (connection.WaitForExit(ToMs(softGrace))) return Outcome.Exited;

        int pid;
        try { pid = connection.Pid; }
        catch (Exception) { pid = 0; }
        var signalled = false;
        if (pid > 0)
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

    private static int ToMs(TimeSpan t) => (int)Math.Clamp(t.TotalMilliseconds, 0, int.MaxValue);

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
