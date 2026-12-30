using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Leftovers;

/// <summary>
/// What the daemon knows about one process when it judges it: read once per process lifetime (pid + start time) from
/// <c>/proc</c>, never its command line beyond the name and arguments the shared snapshot already holds, and only the
/// environment variables <see cref="LeftoverRules.Keys"/> lists (a token is read to prove a marker is there, never kept).
/// </summary>
/// <param name="StartTicks">Field 22 of <c>/proc/&lt;pid&gt;/stat</c>: with the pid, the process's identity.</param>
/// <param name="Cgroup">The process's cgroup path (<c>0::/…</c>), or null.</param>
/// <param name="Env">The listed markers the process's own environment carries.</param>
/// <param name="Session">Field 6 of <c>stat</c>, the process's session id; 0 when unknown.</param>
/// <param name="EnvReadable">
/// False when the environment could not be read: another user's process, or one that made itself non-dumpable (codex
/// does, so even its own user gets EACCES on <c>environ</c>). An empty <paramref name="Env"/> then proves nothing.
/// </param>
internal sealed record ProcFacts(
    int Pid, int ParentPid, uint Uid, ulong StartTicks, string Name, IReadOnlyList<string> Args,
    string? Cgroup, IReadOnlyDictionary<string, string> Env, int Session = 0, bool EnvReadable = true)
{
    public string? Get(string key) => Env.TryGetValue(key, out var v) && v.Length > 0 ? v : null;

    /// <summary>The command, bounded, for logs and the UI.</summary>
    public string Command => Bound(string.Join(' ', new[] { Name }.Concat(Args)), 200);

    private static string Bound(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

/// <summary>What the daemon knows about its own terminals and its host when it judges a process.</summary>
internal sealed class LeftoverContext
{
    public required uint Uid { get; init; }

    /// <summary>The daemon's own cgroup: a process in it is not someone else's because of its cgroup unit.</summary>
    public string? OwnCgroup { get; init; }

    /// <summary>This daemon's instance (<see cref="BeagleTermPaths.InstanceName"/>), normalised.</summary>
    public required string Instance { get; init; }

    /// <summary>The ids of this daemon's terminals that are running.</summary>
    public required IReadOnlySet<string> LiveTerminals { get; init; }

    /// <summary>The root pids of this daemon's running terminals.</summary>
    public required IReadOnlySet<int> LiveTerminalPids { get; init; }

    /// <summary>Terminals this daemon saw end (bounded, most recent kept).</summary>
    public required IReadOnlySet<string> EndedTerminals { get; init; }

    /// <summary>A process of the snapshot by pid, or null when it is gone.</summary>
    public required Func<int, ProcFacts?> Lookup { get; init; }

    /// <summary>Verdicts already reached against this table: a parent is judged once however many children ask.</summary>
    internal Dictionary<int, LeftoverVerdict> Judged { get; } = [];
}

internal enum LeftoverKind
{
    /// <summary>
    /// Not this daemon's to judge: another user's, another instance's, started outside BeagleTerm, a supervisor's (tman, a container),
    /// or of a terminal this daemon never knew.
    /// </summary>
    NotOurs,

    /// <summary>Its terminal or its agent is still running: live work.</summary>
    Live,

    /// <summary>Its owner has ended and it is a follower (a tail, its filter, an agent's tool shell): reaped in auto mode.</summary>
    Clear,

    /// <summary>Its owner has ended, but what it is says it may have been meant to outlive it: reported only.</summary>
    Uncertain,
}

/// <summary>One verdict, with the reason a person reads and the owner it names.</summary>
/// <param name="Root">
/// For a leftover: the topmost leftover of its subtree (itself when its parent is not one). The watch reports, keeps
/// and cleans up a subtree by its root, never per short-lived pid.
/// </param>
internal sealed record LeftoverVerdict(LeftoverKind Kind, string Reason, string? Terminal = null, string? AgentSession = null, int? Root = null)
{
    public bool IsLeftover => Kind is LeftoverKind.Clear or LeftoverKind.Uncertain;
}

/// <summary>
/// The ownership rule for leftover processes: which processes on this host are provably what an agent or a terminal of
/// THIS daemon left behind when it ended. Pure — a fake process table drives every case (LeftoverRulesTests).
///
/// <para>
/// A process is this daemon's to judge only when its own environment says so: <c>BEAGLE_PROCESS_ID</c> (every terminal
/// the daemon spawns carries it, and so does everything started in that terminal) and <c>BEAGLETERM_INSTANCE</c> equal to
/// this daemon's instance. Another user's process (its environment cannot be read anyway), another instance's, or one
/// started outside BeagleTerm is never judged. Neither is anything a supervisor owns — a tman run (<c>TMAN_RUN_ID</c>),
/// a hold (a shared machine's jobs run under tman) or a container, by marker or cgroup unit — those have owners of their own.
/// </para>
/// <para>
/// Then its OWNER decides. An agent's tool processes carry <c>CLAUDE_PID</c> (Claude Code sets it for every child): the
/// agent is running when a process has that pid and started no later than the one judged — a pid reused since is not the
/// agent. Without an agent marker the terminal is the owner: running when the daemon has it live, ended when the daemon
/// saw it end. A terminal the daemon never knew (a daemon restarted without a handover) proves nothing, so it is never a leftover.
/// Anything below a running terminal's root is live, whatever it carries.
/// </para>
/// <para>
/// A proven leftover is <see cref="LeftoverKind.Clear"/> only when it is a follower — <c>tail</c>, the <c>ugrep</c>/<c>grep</c>
/// a Monitor pipes it into, <c>sleep</c>, <c>cat</c>, or an agent's tool shell (<c>bash -c source …/shell-snapshots/…</c>):
/// things that exist to feed a reader, whose reader is gone. Anything else whose owner ended — a server, a build — might
/// have been started to outlive it, so it is <see cref="LeftoverKind.Uncertain"/>: reported, reaped only by a person.
/// </para>
/// <para>
/// <b>A process belongs to the parent that holds it.</b> The markers are inherited, so a long job an agent detached
/// (<c>nohup</c>/<c>setsid codex exec …</c>, reparented to init) keeps the dead agent's <c>CLAUDE_PID</c>, and so does
/// every helper that job spawns long after the agent ended. Judged by its own environment, each of those helpers read
/// as "its agent has ended" — the hub's live <c>codex exec</c> jobs had their <c>codex-code-mode-host</c> children
/// offered for Clean up once a minute, and cleaning up broke the jobs. So a leftover verdict is checked against the
/// living parent: one that HOLDS the process (shares its session, or cannot be shown to be an adopter — codex is
/// non-dumpable, so its environment is unreadable) and is not itself a leftover makes the process its live work. A
/// parent that is a leftover makes the process part of that parent's subtree (<see cref="LeftoverVerdict.Root"/>).
/// Only an ADOPTER — init, a subreaper, a process outside BeagleTerm's terminals in another session — leaves the process
/// to be judged on its own, which is how an orphaned <c>tail -F</c> still reads as a follower.
/// </para>
/// </summary>
internal static class LeftoverRules
{
    internal const string TerminalVar = SessionManagerInstance.ProcessIdEnvVar;
    internal const string InstanceVar = BeagleTermPaths.InstanceVariable;
    internal const string AgentPidVar = "CLAUDE_PID";
    internal const string AgentSessionVar = "CLAUDE_CODE_SESSION_ID";

    /// <summary>Markers of work a supervisor owns: tman runs and holds (a shared machine's jobs all run under tman).</summary>
    internal static readonly string[] OwnedElsewhereVars = ["TMAN_RUN_ID", "TMAN_HOLD_ID"];

    /// <summary>The environment variables read from a process; nothing else of its environment is kept.</summary>
    internal static readonly string[] Keys =
        [TerminalVar, InstanceVar, AgentPidVar, AgentSessionVar, "CLAUDECODE", .. OwnedElsewhereVars];

    /// <summary>Processes that exist only to feed a reader.</summary>
    private static readonly HashSet<string> Followers = new(StringComparer.Ordinal)
        { "tail", "ugrep", "grep", "rg", "sleep", "cat", "stdbuf", "tee" };

    /// <summary>Init and the subreapers that adopt orphans: a process they hold was not started by them.</summary>
    internal static readonly HashSet<string> Adopters = new(StringComparer.Ordinal)
        { "init", "systemd", "tini", "dumb-init", "docker-init", "catatonit", "s6-svscan", "runsvdir" };

    private const int MaxDepth = 64;

    public static LeftoverVerdict Judge(ProcFacts p, LeftoverContext ctx) => Judge(p, ctx, 0);

    private static LeftoverVerdict Judge(ProcFacts p, LeftoverContext ctx, int depth)
    {
        if (ctx.Judged.TryGetValue(p.Pid, out var known)) return known;
        var own = JudgeOwn(p, ctx);
        var verdict = own.IsLeftover ? ByParent(p, own, ctx, depth) : own;
        ctx.Judged[p.Pid] = verdict;
        return verdict;
    }

    /// <summary>
    /// A leftover by its own markers, checked against the parent that holds it: that parent's live work when the parent
    /// is not a leftover, part of the parent's subtree when it is, its own root when its parent only adopted it.
    /// </summary>
    private static LeftoverVerdict ByParent(ProcFacts p, LeftoverVerdict own, LeftoverContext ctx, int depth)
    {
        if (depth >= MaxDepth || p.ParentPid <= 1 || ctx.Lookup(p.ParentPid) is not { } parent || IsAdopter(parent, p))
            return own with { Root = p.Pid };
        var held = Judge(parent, ctx, depth + 1);
        if (held.IsLeftover) return own with { Root = held.Root ?? parent.Pid };
        return new(LeftoverKind.Live,
            $"its parent (pid {parent.Pid} {Path.GetFileName(parent.Name)}) is running and is not a leftover: it is that process's work",
            own.Terminal, own.AgentSession);
    }

    /// <summary>
    /// Whether <paramref name="parent"/> only adopted <paramref name="child"/> (init, a subreaper) rather than started it.
    /// A parent in the child's session started it. A parent whose environment is readable and does not carry the
    /// child's terminal marker (none, or another terminal's — a subreaper someone ran in another terminal) did not
    /// start it: a child inherits its parent's environment, markers included. A parent
    /// whose environment is unreadable cannot be shown to be an adopter, so it holds the child: the safe side, since
    /// what it holds is then never ended.
    /// </summary>
    internal static bool IsAdopter(ProcFacts parent, ProcFacts child)
    {
        if (parent.Pid <= 1 || Adopters.Contains(Path.GetFileName(parent.Name))) return true;
        if (parent.StartTicks > child.StartTicks) return true; // younger than the child: it can only have adopted it
        if (parent.Session != 0 && parent.Session == child.Session) return false;
        return parent.EnvReadable && !string.Equals(parent.Get(TerminalVar), child.Get(TerminalVar), StringComparison.Ordinal);
    }

    private static LeftoverVerdict JudgeOwn(ProcFacts p, LeftoverContext ctx)
    {
        if (p.Uid != ctx.Uid) return new(LeftoverKind.NotOurs, "another user's process");
        if (p.Get(TerminalVar) is not { } terminal) return new(LeftoverKind.NotOurs, "not started in a BeagleTerm terminal");
        if (!string.Equals(BeagleTermPaths.Normalize(p.Get(InstanceVar)), ctx.Instance, StringComparison.Ordinal))
            return new(LeftoverKind.NotOurs, "another BeagleTerm instance's", terminal);
        if (OwnedElsewhere(p, ctx.OwnCgroup) is { } owner) return new(LeftoverKind.NotOurs, owner, terminal);

        var session = p.Get(AgentSessionVar);
        if (ctx.LiveTerminalPids.Contains(p.Pid)) return new(LeftoverKind.Live, "a running terminal", terminal, session);
        if (UnderLiveTerminal(p, ctx)) return new(LeftoverKind.Live, "under a running terminal", terminal, session);

        string ended;
        if (p.Get(AgentPidVar) is { } agentText)
        {
            if (!int.TryParse(agentText, out var agentPid) || agentPid <= 1)
                return new(LeftoverKind.Uncertain, "its agent marker is unreadable", terminal, session);
            if (AgentRunning(agentPid, p, ctx)) return new(LeftoverKind.Live, "its agent is running", terminal, session);
            ended = $"its agent (pid {agentPid}) has ended";
        }
        else if (ctx.LiveTerminals.Contains(terminal)) return new(LeftoverKind.Live, "its terminal is running", terminal, session);
        else if (ctx.EndedTerminals.Contains(terminal)) ended = "its terminal has ended";
        else return new(LeftoverKind.NotOurs, "its terminal is not one this server knows, so nothing shows that it ended", terminal, session);

        return IsFollower(p)
            ? new(LeftoverKind.Clear, ended, terminal, session)
            : new(LeftoverKind.Uncertain, ended + ", but it is not a follower and may have been meant to outlive it", terminal, session);
    }

    /// <summary>
    /// Who else owns the process, or null: a tman run or hold, a container, by marker or by cgroup unit. The
    /// daemon's own cgroup is not evidence: a daemon tman started puts every terminal it spawns in tman's scope.
    /// </summary>
    internal static string? OwnedElsewhere(ProcFacts p, string? ownCgroup = null)
    {
        foreach (var v in OwnedElsewhereVars)
            if (p.Get(v) is not null) return "owned by tman";
        if (p.Cgroup is not { } cg || cg == ownCgroup) return null;
        var unit = cg[(cg.LastIndexOf('/') + 1)..];
        if (unit.StartsWith("tman-", StringComparison.Ordinal)) return "owned by tman";
        if (unit.Contains("hold", StringComparison.Ordinal)) return "a hold's";
        if (cg.Contains("docker", StringComparison.Ordinal) || cg.Contains("containerd", StringComparison.Ordinal)
            || cg.Contains("libpod", StringComparison.Ordinal) || cg.Contains("/lxc", StringComparison.Ordinal))
            return "a container's";
        return null;
    }

    /// <summary>Whether the agent with that pid is the one that started <paramref name="p"/>: alive and no younger than it.</summary>
    internal static bool AgentRunning(int agentPid, ProcFacts p, LeftoverContext ctx) =>
        ctx.Lookup(agentPid) is { } agent && agent.StartTicks <= p.StartTicks;

    internal static bool IsFollower(ProcFacts p)
    {
        var name = Path.GetFileName(p.Name);
        if (Followers.Contains(name)) return true;
        // An agent's tool shell: Claude Code runs every Bash call as `bash -c source <…/shell-snapshots/snapshot-…> …`.
        return name is "bash" or "sh" or "zsh"
            && p.Args.Count >= 2 && p.Args[0] == "-c" && p.Args[1].Contains("/shell-snapshots/snapshot-", StringComparison.Ordinal);
    }

    private static bool UnderLiveTerminal(ProcFacts p, LeftoverContext ctx)
    {
        var at = p.ParentPid;
        for (var hops = 0; at > 1 && hops < 64; hops++)
        {
            if (ctx.LiveTerminalPids.Contains(at)) return true;
            if (ctx.Lookup(at) is not { } parent) return false;
            at = parent.ParentPid;
        }
        return false;
    }
}
