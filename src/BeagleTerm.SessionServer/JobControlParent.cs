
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
/// Ctrl+C typed at a stopped program goes to bash, which holds the terminal then. It stays pending while
/// bash is stopped and, at its default, ended bash the moment it was continued — and the program with it.
/// So bash catches it while it waits (a caught signal, unlike an ignored one, is not inherited by a job).
/// A wrapper started before that fix still dies of one, so the daemon does not write those keys to a
/// stopped program at all (<see cref="WithoutSignalKeys"/>).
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
        "__bt_resume() { trap : INT QUIT; kill -STOP $$; trap - INT QUIT; fg >/dev/null; __bt_s=$?; if [ -n \"$(jobs -sp)\" ]; then __bt_resume; fi; }\n" +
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
        string[] prefix = [.. ParentFlags, Script, ArgZero, executable];
        return (bash, args is { Length: > 0 } ? [.. prefix, .. args] : prefix);
    }

    private static readonly string[] ParentFlags = ["--norc", "--noprofile", "-m", "-c"];

    /// <summary>
    /// The program <paramref name="pid"/> runs as its job, when <paramref name="pid"/> is this parent; null when it is
    /// not one, or the job has not started. Read from the process itself, so a terminal adopted in a live upgrade, or
    /// started by a build whose <see cref="Script"/> differs, is known as well.
    /// </summary>
    internal static int? ProgramOf(int pid)
    {
        if (pid <= 0 || !OperatingSystem.IsLinux()) return null;
        string cmdline;
        try { cmdline = File.ReadAllText($"/proc/{pid}/cmdline"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (!IsParentCommandLine(cmdline.Split('\0'))) return null;
        // `bash -m` puts the job in a group of its own, led by the process it forked; nothing is forked before it.
        return PtyScreenOwners.ChildrenOf(pid)?.Cast<int?>().FirstOrDefault(child => PtyScreenOwners.LeadsItsGroup(child!.Value));
    }

    /// <summary>Whether <paramref name="argv"/> is a command line <see cref="Wrap"/> made (bash, the flags, a script, <see cref="ArgZero"/>).</summary>
    internal static bool IsParentCommandLine(string[] argv) =>
        argv.Length > ParentFlags.Length + 3
        && argv.AsSpan(1, ParentFlags.Length).SequenceEqual(ParentFlags)
        && argv[ParentFlags.Length + 2] == ArgZero;

    /// <summary>
    /// Whether <paramref name="pid"/> — this daemon's own child — is stopped (state <c>T</c>). False
    /// when it cannot be read or is not our child: a pid handed in by a test double, or one reused
    /// after the child was reaped, must never be read as ours, let alone signalled. A terminal adopted in
    /// a live upgrade is NOT our child (its parent, the old daemon, is gone and init has it): its pidfd is
    /// what proves it, see <see cref="IsStopped(BeagleTerm.SessionServer.LiveUpgrade.AdoptedPtyConnection)"/>.
    /// </summary>
    internal static bool IsStopped(int pid) => ReadStat(pid) is { } stat && IsStopped(stat, Environment.ProcessId);

    /// <summary>
    /// <c>pid (comm) state ppid …</c>: comm may hold spaces and parentheses, so fields are counted
    /// from the LAST ')'. True when the state is <c>T</c> and the parent is <paramref name="parent"/>.
    /// </summary>
    internal static bool IsStopped(string stat, int parent)
    {
        var fields = AfterComm(stat);
        return fields.Length >= 2 && fields[0] == "T"
            && int.TryParse(fields[1], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var ppid)
            && ppid == parent;
    }

    internal static string[] AfterComm(string stat)
    {
        var close = stat.LastIndexOf(')');
        return close < 0 ? [] : stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Whether an adopted terminal's parent is stopped. Its pid is read first and its pidfd asked after:
    /// a process that still exists after the read existed during it, so the pid had not been reissued.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    internal static bool IsStopped(LiveUpgrade.AdoptedPtyConnection adopted) =>
        ReadStat(adopted.Pid) is { } stat && AfterComm(stat) is ["T", ..] && adopted.SignalChild(0);

    /// <summary><see cref="Resume(int)"/> for an adopted terminal, through its pidfd: never a reused pid.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    internal static bool Resume(LiveUpgrade.AdoptedPtyConnection adopted) =>
        IsStopped(adopted) && adopted.SignalChild(LinuxSigCont);

    internal static string? ReadStat(int pid)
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
    internal static bool Resume(int pid) => IsStopped(pid) && BeagleTerm.Utilities.UnixSignal.Send(pid, LinuxSigCont);

    /// <summary>
    /// <paramref name="input"/> without the keys the terminal turns into signals (^C, ^\, ^Z). Typed at a
    /// stopped program they reach the parent, not the program, and one written before
    /// <see cref="Script"/> caught them ends with it on resume.
    /// </summary>
    internal static byte[] WithoutSignalKeys(byte[] input) =>
        input.AsSpan().IndexOfAny((byte)0x03, (byte)0x1A, (byte)0x1C) < 0
            ? input
            : Array.FindAll(input, b => b is not (0x03 or 0x1A or 0x1C));
}
