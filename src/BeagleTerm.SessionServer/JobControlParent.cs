using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Gives a PTY program a parent that does job control, so Ctrl+Z suspends it for real.
///
/// <para>
/// A program started straight onto a PTY is its session's leader, and its parent (this daemon) is in
/// another session, so its process group is ORPHANED — and Linux discards SIGTSTP/SIGTTIN/SIGTTOU
/// sent to an orphaned group. Ctrl+Z in Claude Code, vim or less therefore did nothing a user could
/// see: the program released the terminal and waited for a SIGCONT that no shell would send
/// (<see cref="ShelllessSuspend"/> answered that with a SIGCONT at once, which is a redraw, not a
/// suspend). Under an interactive shell the same key stops the program and returns the prompt.
/// </para>
///
/// <para>
/// So the PTY's session leader is <c>bash -m</c> running <see cref="Script"/>: it starts the program
/// as a job in its own process group and gives it the terminal. The group's parent is in the same
/// session, so it is not orphaned and a stop is honoured. When the job stops, bash gets control back
/// and stops ITSELF with SIGSTOP (which, unlike SIGTSTP, is never discarded) — so the daemon sees
/// the session leader in state <c>T</c> (<see cref="IsStopped"/>) and reports the suspension. Resume
/// is a SIGCONT to bash (<see cref="Resume"/>), whose <c>fg</c> hands the terminal back and continues
/// the job. When the job ends, bash exits with its status, so the exit code is the program's.
/// </para>
///
/// <para>
/// Measured shape decisions, each of which failed without it: a stopped job inside a <c>while</c>
/// loop breaks the loop (bash's rule for a foreground job stopped in a loop), so the resume is
/// recursive; bash's own stderr goes to /dev/null so its "[1]+ Stopped" notice never lands on the
/// user's screen, while the job keeps the real stderr (fd 3); <c>--norc --noprofile</c> and the
/// BASH_ENV hand-off keep the user's startup files out of the wrapper (a non-interactive bash reads
/// BASH_ENV), while the program still gets BASH_ENV exactly as it was.
/// </para>
///
/// <para>
/// Linux only: detection reads <c>/proc</c>. A host without bash, Windows (ConPTY has no job control)
/// and macOS keep the direct launch, where <see cref="ShelllessSuspend"/> still keeps Ctrl+Z from
/// hanging the program. <c>BEAGLE_JOB_CONTROL=off</c> in the daemon's environment switches it off.
/// </para>
/// </summary>
internal static class JobControlParent
{
    internal const string ArgZero = "beagle-job";
    internal const string BashEnvHandOff = "__BEAGLE_BASH_ENV";
    internal const string SwitchEnvVar = "BEAGLE_JOB_CONTROL";

    internal const string Script =
        "if [ -n \"${" + BashEnvHandOff + "+x}\" ]; then export BASH_ENV=\"$" + BashEnvHandOff + "\"; unset " + BashEnvHandOff + "; fi\n" +
        "exec 3>&2 2>/dev/null\n" +
        "__bt_resume() { kill -STOP $$; fg >/dev/null; __bt_s=$?; if [ -n \"$(jobs -sp)\" ]; then __bt_resume; fi; }\n" +
        "\"$@\" 2>&3 3>&-\n" +
        "__bt_s=$?\n" +
        "if [ -n \"$(jobs -sp)\" ]; then __bt_resume; fi\n" +
        "exit $__bt_s\n";

    private static readonly string[] BashCandidates = ["/bin/bash", "/usr/bin/bash"];

    /// <summary>The bash to use, or null when this host gets no job-control parent.</summary>
    internal static string? FindBash(Func<string, bool>? exists = null, string? switchValue = null)
    {
        if (!OperatingSystem.IsLinux()) return null;
        switchValue ??= Environment.GetEnvironmentVariable(SwitchEnvVar);
        if (string.Equals(switchValue, "off", StringComparison.OrdinalIgnoreCase)) return null;
        exists ??= File.Exists;
        return BashCandidates.FirstOrDefault(exists);
    }

    /// <summary>
    /// The command line that runs <paramref name="executable"/> as a job under the parent. Moves a
    /// BASH_ENV in <paramref name="environment"/> aside for the wrapper, which puts it back for the program.
    /// </summary>
    internal static (string App, string[] Args) Wrap(string bash, string executable, string[]? args,
        IDictionary<string, string> environment)
    {
        if (environment.Remove("BASH_ENV", out var bashEnv)) environment[BashEnvHandOff] = bashEnv;
        string[] prefix = ["--norc", "--noprofile", "-m", "-c", Script, ArgZero, executable];
        return (bash, args is { Length: > 0 } ? [.. prefix, .. args] : prefix);
    }

    /// <summary>
    /// Whether <paramref name="pid"/> — this daemon's own child — is stopped (state <c>T</c>). False
    /// when it cannot be read or is not our child: a pid handed in by a test double, or one reused
    /// after the child was reaped, must never be read as ours, let alone signalled.
    /// </summary>
    internal static bool IsStopped(int pid) => ReadStat(pid) is { } stat && IsStopped(stat, Environment.ProcessId);

    /// <summary>
    /// <c>pid (comm) state ppid …</c>: comm may hold spaces and parentheses, so fields are counted
    /// from the LAST ')'. True when the state is <c>T</c> and the parent is <paramref name="parent"/>.
    /// </summary>
    internal static bool IsStopped(string stat, int parent)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0) return false;
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 2 && fields[0] == "T"
            && int.TryParse(fields[1], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var ppid)
            && ppid == parent;
    }

    private static string? ReadStat(int pid)
    {
        if (pid <= 0 || !OperatingSystem.IsLinux()) return null;
        try { return File.ReadAllText($"/proc/{pid}/stat"); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private const int LinuxSigCont = 18;

    /// <summary>
    /// Continues a stopped parent, which then <c>fg</c>s the job: the terminal goes back to it and it
    /// is continued. Only a stopped child of this daemon is signalled (see <see cref="IsStopped(int)"/>).
    /// </summary>
    internal static bool Resume(int pid) => IsStopped(pid) && kill(pid, LinuxSigCont) == 0;

    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);
}
