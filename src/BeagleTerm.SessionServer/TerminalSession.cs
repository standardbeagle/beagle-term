using System.Globalization;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>One process of a terminal's session, as <c>/proc</c> tells it.</summary>
/// <param name="StartTicks">With the pid, the process's identity: a reused pid has another start.</param>
/// <param name="Foreground">The terminal's foreground group (<c>tpgid</c>), or -1.</param>
internal readonly record struct SessionMember(
    int Pid, ulong StartTicks, char State, int Parent, int Group, int Session, int Foreground)
{
    public bool Gone => State is 'Z' or 'X';
}

/// <summary>The process table a <see cref="TerminalSession"/> reads and the signals it sends; replaced by tests.</summary>
internal interface ISessionTable
{
    /// <summary>The process now, or null when no process has that pid.</summary>
    SessionMember? Read(int pid);

    /// <summary>Every process whose session is <paramref name="session"/>, ended ones left out.</summary>
    IReadOnlyList<SessionMember> Members(int session);

    /// <summary>Whether the process ignores SIGHUP: <c>nohup</c>, or <c>trap '' HUP</c>. Null when it cannot be read.</summary>
    bool? IgnoresHangup(int pid);

    /// <summary>The id of the terminal the process was started in (<c>BEAGLE_PROCESS_ID</c>), from its own environment.</summary>
    string? Marker(int pid);

    /// <summary>The process's command line. A child that was forked and has not started its own program has its parent's.</summary>
    string? Program(int pid);

    /// <summary>The program a <see cref="JobControlParent"/> runs as its job; null when the process is not one.</summary>
    int? JobOf(int pid);

    /// <summary>Signals exactly that process, never a later one with its pid.</summary>
    bool Signal(SessionMember member, int signal);
}

/// <summary>
/// What runs in one terminal, for <see cref="PtyTermination"/> to end (Linux). The terminal's own process is the leader of
/// a session (<c>forkpty</c>), and everything started in it is in that session unless it left it.
///
/// <para>
/// Hanging up the leader alone is not enough; each case is forced in <c>TerminalSessionLinuxTests</c>. Most terminals'
/// leader is a <see cref="JobControlParent"/> and the user's shell its job. The kernel passes the leader's end on to the
/// foreground group only, so while the shell runs a program, only that program hears it: the shell takes it for a finished
/// command, and a loop goes on with the next one. And a shell only notes a hangup and acts on it between its own steps.
/// One that is about to wait for its program waits for as long as that runs. One that is about to start a program starts
/// it, and ends before that program is in its job table or in the foreground. And a child that has not yet become its
/// program still has the shell's handler: it notes the hangup, and forgets it when the program starts.
/// </para>
/// <para>
/// So the foreground is ended as a whole: the terminal's own program (the parent's job, or the leader itself), the
/// foreground group, and what is between them. All of it is stopped while the session is recorded (<see cref="Freeze"/>)
/// and hung up while it is stopped (<see cref="HangUp"/>): a pending signal is handled before a process runs on, so whatever
/// a shell starts from there it starts with the hangup already noted, and it has no chance to run a <c>disown</c> for it.
/// The job-control parent is hung up last, when its job has ended, because the terminal's foreground is known only for as
/// long as the leader lives. What the shell was starting then, or started after, is hung up as it becomes its own program
/// (<see cref="HangUpForeground"/> while the shell waits for it, <see cref="HangUpLateChildren"/> once all has ended).
/// </para>
/// <para><b>What is never ended:</b></para>
/// <list type="bullet">
/// <item><c>setsid</c>: it has a session of its own, so it is not a member.</item>
/// <item><c>nohup</c>: it ignores SIGHUP, and its shell does not.</item>
/// <item><c>disown</c>, and any background job: it was in the record and not in the foreground. Its shell hangs up the
/// jobs it still owns, and only that shell knows which.</item>
/// <item>What any of those started: its parent or its process group is one of theirs.</item>
/// <item>A reused pid: every signal goes through a pidfd checked against the start time. A reused session number: once
/// the leader is gone a member also has to carry this terminal's <c>BEAGLE_PROCESS_ID</c>.</item>
/// </list>
/// <para>
/// What stays ambiguous is left running and logged: a background job of a shell that had to be killed, or one the shell
/// was starting in the background at that very moment (nobody can tell either from a disowned one), and one whose
/// environment or signals cannot be read. A foreground program that handles the hangup and stays is left, as it always was.
/// </para>
/// </summary>
internal sealed class TerminalSession
{
    internal const int SigHup = 1, SigKill = 9, SigCont = 18, SigStop = 19;

    /// <summary>How long a stop, or a child the stopped shell had just forked, may take to settle.</summary>
    internal static readonly TimeSpan SettleBound = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Round = TimeSpan.FromMilliseconds(50);
    private const int MaxRounds = 20;

    private readonly ISessionTable _table;
    private readonly SessionMember _leader;
    private readonly string? _marker;
    /// <summary>The terminal's own program: the leader, or the job of a leader that is a <see cref="JobControlParent"/>.</summary>
    private SessionMember _own;
    /// <summary>What <see cref="Freeze"/> stopped, by pid: the leader and the foreground.</summary>
    private readonly Dictionary<int, SessionMember> _ending = [];
    /// <summary>Children of those shells that were not their own program yet at that time.</summary>
    private IReadOnlyList<SessionMember> _copies = [];
    /// <summary>Everything else in the session at that time; null until then.</summary>
    private IReadOnlyList<SessionMember>? _background;
    /// <summary>What starts programs in it, by pid: the command line, which a child has until its own program starts.</summary>
    private readonly Dictionary<int, string> _shells = [];

    private TerminalSession(ISessionTable table, SessionMember leader, string? marker)
    {
        _table = table;
        _leader = _own = leader;
        _marker = marker;
    }

    /// <summary>
    /// The session of a connection's live child, or null when there is none to speak of: not Linux, the child has exited,
    /// it leads no session (a pipes child), or it is not provably this connection's (a test double's made-up pid).
    /// </summary>
    public static TerminalSession? Of(IPtyConnection connection)
    {
        if (!OperatingSystem.IsLinux()) return null;
        int pid;
        try { pid = connection.Pid; }
        catch (Exception) { return null; }
        if (pid <= 1) return null;
        var session = Of(ProcSessionTable.Instance, pid, leader => connection switch
        {
            AdoptedPtyConnection adopted => adopted.SignalChild(0),
            HostPtyConnection hosted => leader.Parent == hosted.Client.HostPid,
            _ => leader.Parent == Environment.ProcessId,
        });
        // Asked after the start time was read: a child that had not exited then is the process that was read.
        return session is not null && !connection.WaitForExit(0) ? session : null;
    }

    internal static TerminalSession? Of(ISessionTable table, int pid, Func<SessionMember, bool> isOurs) =>
        table.Read(pid) is { Gone: false } leader && leader.Session == pid && isOurs(leader)
            ? new TerminalSession(table, leader, table.Marker(pid))
            : null;

    /// <summary>Whether the leader only waits for the terminal's own program.</summary>
    public bool UnderJobParent => _own != _leader;

    /// <summary>
    /// Stops the foreground and records the session; <see cref="Thaw"/> must follow. The foreground can change until its
    /// shells have stopped, and a child one of them had only just forked is given a moment to take it.
    /// </summary>
    public void Freeze()
    {
        Stop(_leader);
        var until = Environment.TickCount64 + (long)SettleBound.TotalMilliseconds;
        while (true)
        {
            // Before the list, so that its state is never older than this: a stopped leader starts nothing.
            if (_own == _leader && _table.JobOf(_leader.Pid) is { } job && _table.Read(job) is { } own && own.Session == _leader.Pid) _own = own;
            var members = _table.Members(_leader.Pid);
            AddShell(_leader);
            AddShell(_own);
            var settled = members.All(m => !_ending.ContainsKey(m.Pid) || m.State is 'T' or 't');
            foreach (var m in Foreground(members).Where(m => !_ending.ContainsKey(m.Pid) && !IsCopy(m)).ToList())
            {
                Stop(m);
                settled = false;
            }
            if ((settled && !members.Any(Unsettled)) || Environment.TickCount64 >= until)
            {
                _copies = [.. members.Where(m => !_ending.ContainsKey(m.Pid) && IsCopy(m) && InForeground(m))];
                _background = [.. members.Where(m => !_ending.ContainsKey(m.Pid) && !_copies.Contains(m))];
                return;
            }
            Thread.Sleep(2);
        }
    }

    private void Stop(SessionMember m)
    {
        _ending[m.Pid] = m;
        _table.Signal(m, SigStop);
    }

    /// <summary>The foreground group, what waits for it up to the terminal's own program, and that program; parents first.</summary>
    private List<SessionMember> Foreground(IReadOnlyList<SessionMember> members)
    {
        var byPid = members.ToDictionary(m => m.Pid);
        var found = new HashSet<int>();
        if (!byPid.TryGetValue(_leader.Pid, out var leader) || leader.StartTicks != _leader.StartTicks) return [];
        if (byPid.ContainsKey(_own.Pid)) found.Add(_own.Pid);
        foreach (var m in members.Where(m => m.Group == leader.Foreground))
        {
            found.Add(m.Pid);
            for (var at = m; at.Pid != _leader.Pid && byPid.TryGetValue(at.Parent, out var parent) && found.Add(parent.Pid); at = parent)
                AddShell(parent);
        }
        return [.. found.Select(p => byPid[p]).OrderBy(Depth)];

        int Depth(SessionMember m)
        {
            var depth = 0;
            for (var at = m; depth < members.Count && byPid.TryGetValue(at.Parent, out var parent); at = parent) depth++;
            return depth;
        }
    }

    private bool InForeground(SessionMember m) =>
        m.Group == m.Foreground || (_ending.TryGetValue(m.Parent, out var shell) && m.Group == shell.Group);

    private void AddShell(SessionMember m)
    {
        if (_table.Program(m.Pid) is { } program) _shells[m.Pid] = program;
    }

    /// <summary>
    /// Hangs up the foreground: while it is stopped, so that nothing in it runs on without having been told. A job-control
    /// parent is left to wait for its job; <see cref="PtyTermination"/> hangs it up when <see cref="OwnProgramEnded"/>.
    /// </summary>
    public void HangUp()
    {
        foreach (var m in _ending.Values.Concat(_copies))
            if (!UnderJobParent || m.Pid != _leader.Pid) _table.Signal(m, SigHup);
    }

    /// <summary>
    /// Continues everything <see cref="Freeze"/> stopped, children first: a shell must not find its program stopped.
    /// Harmless for what is not stopped, or gone.
    /// </summary>
    public void Thaw()
    {
        foreach (var m in _ending.Values.Reverse()) _table.Signal(m, SigCont);
    }

    /// <summary>Whether the terminal's own program has ended.</summary>
    public bool OwnProgramEnded => Now(_own) is null;

    private bool Unsettled(SessionMember m) =>
        IsCopy(m) && _ending.TryGetValue(m.Parent, out var shell) && (m.Group == shell.Group || m.Group != m.Foreground);

    /// <summary>Forked by a shell of the foreground and not its own program yet (or a subshell, which never becomes one).</summary>
    private bool IsCopy(SessionMember m) =>
        !_ending.ContainsKey(m.Pid) && !_shells.ContainsKey(m.Pid) && _table.Program(m.Pid) is { } program && _shells.ContainsValue(program);

    /// <summary>Hangs up the foreground job of a shell that is still there: it waits for one it started after its own hangup.</summary>
    public void HangUpForeground()
    {
        var members = _table.Members(_leader.Pid);
        // Read after the list: while the leader lives, its session's number is nobody else's.
        if (Now(_leader) is not { } leader || Now(_own) is not { } own || leader.Foreground <= 0 || leader.Foreground == own.Group) return;
        foreach (var m in members.Where(m => m.Group == leader.Foreground)) _table.Signal(m, SigHup);
    }

    /// <summary>
    /// Kills a terminal whose own program did not end of the hangup, with that program's group and the foreground.
    /// Background jobs are left: whether one was disowned cannot be told. So is a <c>nohup</c> in the foreground, which can
    /// be told when the program itself does not ignore the hangup (what it starts inherits that).
    /// </summary>
    public bool KillHard()
    {
        _table.Signal(_leader, SigStop); // so they start nothing between the list and the kill
        _table.Signal(_own, SigStop);
        var members = _table.Members(_leader.Pid);
        // While that program lives, its session's number is nobody else's, so every member is this terminal's.
        if (Now(_own) is not { } own) return false;
        var inherited = _table.IgnoresHangup(own.Pid) is not false;
        var foreground = Foreground(members).Select(m => m.Pid).ToHashSet();
        foreach (var m in members)
        {
            if (m.Pid == own.Pid || m.Pid == _leader.Pid) continue;
            if (m.Group != own.Group && m.Group != _leader.Group && !foreground.Contains(m.Pid) && !(_ending.TryGetValue(m.Pid, out var e) && e.StartTicks == m.StartTicks))
                Left(m, "a background job of a terminal that had to be killed; it may have been disowned");
            else if (!inherited && _table.IgnoresHangup(m.Pid) is true) Left(m, "it ignores the hangup");
            else _table.Signal(m, SigKill);
        }
        var sent = _table.Signal(own, SigKill);
        return UnderJobParent ? _table.Signal(_leader, SigKill) || sent : sent;
    }

    /// <summary>
    /// Hangs up what a shell was starting when the session was recorded, or started after. Call once the terminal has ended.
    /// A child that is still a copy of the shell is hung up again, because it forgets the hangup when its program starts.
    /// </summary>
    public void HangUpLateChildren()
    {
        if (_background is null) return;
        var told = new HashSet<int>();
        var heard = new HashSet<int>();
        for (var round = 0; round < MaxRounds; round++)
        {
            var late = Late(told).Where(m => !heard.Contains(m.Pid)).ToList();
            if (late.Count == 0) return;
            foreach (var m in late)
            {
                var copy = IsCopy(m); // asked first: what was its own program before the signal has heard it
                _table.Signal(m, SigHup);
                if (!copy) heard.Add(m.Pid);
            }
            Thread.Sleep(Round);
        }
    }

    private List<SessionMember> Late(HashSet<int> told)
    {
        var members = _table.Members(_leader.Pid);
        // What was there before and outlived the hangup, and the groups of its background; what those start is theirs.
        var kept = members.Where(m => _background!.Any(b => Same(b, m))).ToList();
        var groups = kept.Select(m => m.Group).ToHashSet();
        var pids = kept.Concat(members.Where(m => _ending.Values.Any(e => Same(e, m)))).Select(m => m.Pid).ToHashSet();
        var late = new List<SessionMember>();
        foreach (var m in members.OrderBy(m => m.StartTicks))
        {
            if (pids.Contains(m.Pid)) continue;
            var why = _marker is null || _table.Marker(m.Pid) != _marker ? "it cannot be shown to be this terminal's"
                : groups.Contains(m.Group) || pids.Contains(m.Parent) ? "started by a program that outlived the hangup"
                : _table.IgnoresHangup(m.Pid) is not false ? "it ignores the hangup"
                : null;
            if (why is null) { late.Add(m); continue; }
            pids.Add(m.Pid);
            if (told.Add(m.Pid)) Left(m, why);
        }
        return late;
    }

    private static bool Same(SessionMember a, SessionMember b) => a.Pid == b.Pid && a.StartTicks == b.StartTicks;

    /// <summary>The process as it is now; null when it has ended, whatever has its pid since.</summary>
    private SessionMember? Now(SessionMember m) => _table.Read(m.Pid) is { Gone: false } now && Same(now, m) ? now : null;

    private void Left(SessionMember m, string why) =>
        ServerLog.Log($"pty terminate: left pid {m.Pid} of the terminal of pid {_leader.Pid} running: {why}");
}

/// <summary><see cref="ISessionTable"/> over <c>/proc</c> and pidfds.</summary>
internal sealed class ProcSessionTable : ISessionTable
{
    public static readonly ProcSessionTable Instance = new();
    private const int MaxEnvironBytes = 256 * 1024;

    public SessionMember? Read(int pid)
    {
        try { return Parse(pid, File.ReadAllText($"/proc/{pid}/stat")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public IReadOnlyList<SessionMember> Members(int session)
    {
        var members = new List<SessionMember>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
            if (int.TryParse(Path.GetFileName(dir.AsSpan()), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                && Read(pid) is { Gone: false } m && m.Session == session)
                members.Add(m);
        return members;
    }

    public bool? IgnoresHangup(int pid)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
                if (line.StartsWith("SigIgn:", StringComparison.Ordinal))
                    return ulong.TryParse(line.AsSpan(7).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var mask)
                        ? (mask & 1) != 0 : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    public string? Marker(int pid)
    {
        try
        {
            using var fs = new FileStream($"/proc/{pid}/environ", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            var block = new byte[MaxEnvironBytes];
            var n = fs.ReadAtLeast(block, block.Length, throwOnEndOfStream: false);
            return Leftovers.LinuxLeftoverHost.ParseEnv(block.AsSpan(0, n), [SessionManagerInstance.ProcessIdEnvVar])
                .GetValueOrDefault(SessionManagerInstance.ProcessIdEnvVar) is { Length: > 0 } id ? id : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public string? Program(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/cmdline") is { Length: > 0 } line ? line : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public int? JobOf(int pid) => JobControlParent.ProgramOf(pid);

    public bool Signal(SessionMember member, int signal)
    {
        if (member.Pid <= 1) return false;
        var fd = UnixHandles.PidfdOpen(member.Pid);
        if (fd < 0 && UnixHandles.LastError == UnixHandles.ESrch) return false;
        try
        {
            // Checked with the pidfd already open: the process signalled is the one that was listed.
            if (Read(member.Pid) is not { } now || now.StartTicks != member.StartTicks) return false;
            return (fd >= 0 ? UnixHandles.PidfdSendSignal(fd, signal) : UnixHandles.kill(member.Pid, signal)) == 0;
        }
        finally { if (fd >= 0) UnixHandles.close(fd); }
    }

    /// <summary>Pure parse of <c>stat</c>: "pid (comm) state ppid pgrp session tty tpgid …"; comm may hold spaces and parentheses.</summary>
    internal static SessionMember? Parse(int pid, string stat)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0) return null;
        var f = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return f.Length > 19 && int.TryParse(f[1], out var parent) && int.TryParse(f[2], out var group)
            && int.TryParse(f[3], out var session) && int.TryParse(f[5], out var foreground) && ulong.TryParse(f[19], out var start)
            ? new SessionMember(pid, start, f[0][0], parent, group, session, foreground) : null;
    }
}
