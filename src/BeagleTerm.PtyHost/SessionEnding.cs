using System.Globalization;
using System.Runtime.InteropServices;

namespace BeagleTerm.PtyHost;

/// <summary>
/// Every process of one terminal's session (Linux): the terminal's program is its session's leader (<c>forkpty</c>), and
/// everything it runs stays in that session unless it leaves on purpose (<c>setsid</c>, <c>nohup</c> + a new session).
/// Ending a terminal ends its session.
///
/// <para>
/// Neither the hangup of a closed PTY nor a tree kill that starts at the leader is enough. The kernel's hangup signals the
/// leader and the foreground process group only, and a tree kill walks children from a leader that may already be gone (its
/// children are then init's). Under the daemon's job-control parent (<c>bash -m</c>, which runs the program as a job in a
/// group of its own) an interactive shell running a command is in NEITHER group: its command holds the terminal. That shell
/// survived every close and looped on a deleted <c>/dev/pts</c> for good. A session id outlives its leader, so the members
/// are found by it and every group gets the hangup a terminal's close means.
/// </para>
/// <para>
/// A hangup and nothing harder, as a terminal's own close and an interactive bash's exit do: a program started with
/// <c>nohup</c> to outlive its terminal ignores it and keeps running, as it would anywhere else.
/// </para>
/// </summary>
internal static class SessionEnding
{
    private const int SIGHUP = 1;
    private const int SIGCONT = 18;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    [DllImport("libc", EntryPoint = "getsid", SetLastError = true)]
    private static extern int GetSid(int pid);

    /// <summary>Whether <paramref name="sid"/> is a session this process may end: Linux, a real id, and not its own.</summary>
    private static bool Endable(int sid) => OperatingSystem.IsLinux() && sid > 1 && sid != GetSid(0);

    /// <summary>The processes in session <paramref name="sid"/>, with their groups (zombies left out: they have ended).</summary>
    internal static List<(int Pid, int Group)> Members(int sid)
    {
        var members = new List<(int, int)>();
        if (!OperatingSystem.IsLinux()) return members;
        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories("/proc"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return members; }
        foreach (var dir in dirs)
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
            string stat;
            try { stat = File.ReadAllText(Path.Combine(dir, "stat")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            // pid (comm) state ppid pgrp session …: comm may hold spaces and parentheses, so count from the last ')'.
            var close = stat.LastIndexOf(')');
            if (close < 0) continue;
            var f = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 4 || f[0] is "Z" or "X") continue;
            if (!int.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var session) || session != sid) continue;
            if (int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var group)) members.Add((pid, group));
        }
        return members;
    }

    /// <summary>
    /// The process groups of session <paramref name="sid"/>, read while its leader still runs, so the number cannot be
    /// another session's. Empty when this process may not end it.
    /// </summary>
    internal static HashSet<int> Groups(int sid) =>
        Endable(sid) ? Members(sid).Select(m => m.Group).Where(g => g > 1).ToHashSet() : [];

    /// <summary>
    /// Hangs up each of <paramref name="before"/> (from <see cref="Groups"/>) that still has a member in session
    /// <paramref name="sid"/>: SIGHUP, then SIGCONT so a stopped one hears it. Once the leader is gone its pid is free for
    /// reuse, but not while a process still has it as its session or group: a group that still has a member in the session
    /// is the one that was read, never a new one with the same number.
    /// </summary>
    internal static int HangUp(int sid, IReadOnlySet<int> before)
    {
        if (before.Count == 0 || !Endable(sid)) return 0;
        var groups = Members(sid).Select(m => m.Group).Where(before.Contains).Distinct().ToList();
        foreach (var g in groups)
        {
            Kill(-g, SIGHUP);
            Kill(-g, SIGCONT);
        }
        return groups.Count;
    }
}
