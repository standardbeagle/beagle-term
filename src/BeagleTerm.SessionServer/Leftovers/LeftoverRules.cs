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
/// <param name="HasTty">It has a controlling terminal. A session leader that has one is what an open terminal runs.</param>
/// <param name="IgnoresHangup">It ignores SIGHUP, as <c>nohup</c> starts a program and as that program's children inherit it.</param>
internal sealed record ProcFacts(
    int Pid, int ParentPid, uint Uid, ulong StartTicks, string Name, IReadOnlyList<string> Args,
    string? Cgroup, IReadOnlyDictionary<string, string> Env, int Session = 0, bool EnvReadable = true,
    bool HasTty = false, bool IgnoresHangup = false)
{
    /// <summary>The program of an open terminal: this server's, another's, tmux's or screen's. A terminal that closed takes the tty from it.</summary>
    public bool IsOpenTerminal => HasTty && Session == Pid;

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

    /// <summary>What became of a terminal that is neither running here nor seen to end here (<see cref="TerminalFate"/>).</summary>
    public Func<string, TerminalFate> FateOf { get; init; } = static _ => TerminalFate.Unknown;

    /// <summary>Whether a tman run or hold has ended, by its id and the store its processes name: from then on it owns nothing. Default: not known to.</summary>
    public Func<string, string?, bool> RunOver { get; init; } = static (_, _) => false;

    /// <summary>A pid that is in the process table but could not be read: it is not proof that its process ended.</summary>
    public Func<int, bool> Unreadable { get; init; } = static _ => false;

    /// <summary>A process of the snapshot by pid, or null when it is gone.</summary>
    public required Func<int, ProcFacts?> Lookup { get; init; }

    /// <summary>Whether a process's output is a pipe that nobody can read any more (<see cref="ILeftoverHost.OutputIsUnread"/>). Default: not known to be.</summary>
    public Func<int, bool> OutputIsUnread { get; init; } = static _ => false;

    /// <summary>The processes that can write into the pipe a process reads (<see cref="ILeftoverHost.InputWriters"/>); null when that cannot be told, the default.</summary>
    public Func<int, IReadOnlyCollection<int>?> InputWriters { get; init; } = static _ => null;

    /// <summary>Verdicts already reached against this table: a parent is judged once however many children ask.</summary>
    internal Dictionary<int, LeftoverVerdict> Judged { get; } = [];
}

/// <summary>What a server found out about a terminal it does not hold.</summary>
internal enum TerminalFate
{
    /// <summary>Nothing here says that it ended.</summary>
    Unknown,
    /// <summary>It runs: under another server, or this one is still taking it over.</summary>
    Open,
    /// <summary>It was a terminal of this host's servers, and its program is gone.</summary>
    Ended,
}

internal enum LeftoverKind
{
    /// <summary>
    /// Not this daemon's to judge: another user's, another instance's, started outside BeagleTerm, or a supervisor's
    /// (tman, a container).
    /// </summary>
    NotOurs,

    /// <summary>Its terminal or its agent is still running: live work.</summary>
    Live,

    /// <summary>Its owner has provably ended, or it is a follower that nobody holds and nobody reads (<see cref="LeftoverVerdict.Unread"/>).</summary>
    Ended,

    /// <summary>A terminal of this instance started it, and nothing shows whether that owner ended.</summary>
    Unproven,
}

/// <summary>One verdict, with the reason a person reads and the owner it names.</summary>
/// <param name="Root">
/// For a leftover: the topmost leftover of its subtree (itself when its parent is not one). The watch reports, keeps
/// and cleans up a subtree by its root, never per short-lived pid.
/// </param>
/// <param name="Unread">It is a follower whose parent is gone and whose output nobody reads: over, whether its agent runs or not.</param>
internal sealed record LeftoverVerdict(LeftoverKind Kind, string Reason, string? Terminal = null, string? AgentSession = null, int? Root = null,
    bool Unread = false)
{
    public bool IsLeftover => Kind is LeftoverKind.Ended or LeftoverKind.Unproven;
}

/// <summary>What is to be done with a leftover and everything under it.</summary>
internal enum TreeStanding
{
    /// <summary>Live work is in it: never listed, never ended, whoever asks.</summary>
    Live,
    /// <summary>Meant to outlive its owner: left alone until it has been idle for <see cref="LeftoverWatch.IdleFor"/>, or until the time it declared.</summary>
    Detached,
    /// <summary>Whose it is could not be proven: left alone, and reported as a fault of BeagleTerm's.</summary>
    Unproven,
    /// <summary>Its owner ended, or nobody reads it any more, and nothing says it may outlive that.</summary>
    Clear,
}

/// <param name="Until">For <see cref="TreeStanding.Detached"/>: the time it declared; null: it is over once it is idle.</param>
internal sealed record TreeVerdict(TreeStanding Standing, string Reason, DateTimeOffset? Until = null);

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
/// That proves who ended. Whether the process may go too is asked of its whole tree (<see cref="JudgeTree"/>): one live
/// thing in it - an agent, an open terminal, a tman run, another user's or instance's process - and nothing of it is touched.
/// Otherwise it is ended, a server or build as much as a follower, unless it was meant to outlive its owner: started detached
/// (a session of its own, as <c>setsid</c> makes, or SIGHUP ignored, as <c>nohup</c> does), or with <see cref="UntilVar"/>.
/// Followers (<c>tail</c>, the <c>ugrep</c>/<c>grep</c> a Monitor pipes it into, an agent's tool shell) feed a reader that
/// is gone, and Claude Code gives every tool shell a session of its own: for them detached means nothing.
/// </para>
/// <para>
/// One thing is over while its owner still runs: a follower whose parent is gone and whose output is a pipe that no process can
/// read (<see cref="IsUnread"/>). It can only wait to write to nobody. On 31 Dec 2026 a living agent's shell had left 169 of them.
/// A reader anywhere, output to anything but a pipe, or a living parent keeps it. So does whatever still writes into it, for that would
/// break on its next write (<c>server | grep ready</c>), unless it is such a follower too (<c>tail -f x | grep y</c>).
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

    /// <summary>
    /// Set by whoever starts something that must outlive them: an ISO 8601 time. Until then the process and what it starts are
    /// left alone however idle they are; after it they are ended, detached or not. One that cannot be read says nothing.
    /// </summary>
    internal const string UntilVar = "BEAGLE_UNTIL";

    /// <summary>The path of the command a shell ran, which bash and zsh put in its environment.</summary>
    internal const string LastCommandVar = "_";

    /// <summary>Markers of work a supervisor owns: tman runs and holds (a shared machine's jobs all run under tman).</summary>
    internal static readonly string[] OwnedElsewhereVars = ["TMAN_RUN_ID", "TMAN_HOLD_ID"];

    /// <summary>Where the tman that started a process keeps its records, when not in its usual place.</summary>
    private const string TmanStoreVar = "TMAN_HOME";

    /// <summary>The environment variables read from a process; nothing else of its environment is kept.</summary>
    internal static readonly string[] Keys =
        [TerminalVar, InstanceVar, AgentPidVar, AgentSessionVar, "CLAUDECODE", UntilVar, LastCommandVar, TmanStoreVar, .. OwnedElsewhereVars];

    /// <summary>How the unit of a tman run's processes begins; the run's id follows.</summary>
    private const string TmanUnit = "tman-";

    /// <summary>Processes that exist only to feed a reader.</summary>
    private static readonly HashSet<string> Followers = new(StringComparer.Ordinal)
        { "tail", "ugrep", "grep", "rg", "sleep", "cat", "stdbuf", "tee" };

    /// <summary>The followers that do nothing but write what they read to their output. Not <c>sleep</c>, which never writes.</summary>
    private static readonly HashSet<string> StreamFollowers = new(StringComparer.Ordinal)
        { "tail", "ugrep", "grep", "rg", "cat", "stdbuf", "tee" };

    /// <summary>Init and the subreapers that adopt orphans: a process they hold was not started by them.</summary>
    internal static readonly HashSet<string> Adopters = new(StringComparer.Ordinal)
        { "init", "systemd", "tini", "dumb-init", "docker-init", "catatonit", "s6-svscan", "runsvdir" };

    /// <summary>A container's client: ending <c>docker run</c> stops the container, which has an owner and a clean-up of its own.</summary>
    private static readonly HashSet<string> ContainerClients = new(StringComparer.Ordinal) { "docker", "podman", "nerdctl" };

    /// <summary>BeagleTerm's own servers. They end by their own rules, and terminals hang on them.</summary>
    private static readonly string[] OwnServers = ["BeagleTerm.SessionServer", "BeagleTerm.PtyHost"];

    private const int MaxDepth = 64;

    public static LeftoverVerdict Judge(ProcFacts p, LeftoverContext ctx) => Judge(p, ctx, 0);

    /// <summary>
    /// A leftover root with everything under it (<paramref name="members"/>, the root first, facts read just now). Each member
    /// answers for itself here, not through its parent: the parents are what is being judged.
    /// </summary>
    public static TreeVerdict JudgeTree(LeftoverVerdict root, IReadOnlyList<ProcFacts> members, LeftoverContext ctx, DateTimeOffset now)
    {
        string? unproven = root.Kind == LeftoverKind.Unproven ? root.Reason : null;
        DateTimeOffset? until = null;
        ProcFacts? detached = null;
        foreach (var m in members)
        {
            if (AgentProcessDetector.Match(new(m.Pid, m.ParentPid, m.Name, m.Args)) is { } agent)
                return new(TreeStanding.Live, $"an agent runs in it (pid {m.Pid} {agent})");
            if (m.IsOpenTerminal) return new(TreeStanding.Live, $"an open terminal is in it (pid {m.Pid})");
            var own = JudgeOwn(m, ctx);
            if (own.Kind == LeftoverKind.Live || (own.Kind == LeftoverKind.NotOurs && (root.Unread || HasOtherOwner(m, ctx))))
                return new(TreeStanding.Live, $"live work is in it (pid {m.Pid}: {own.Reason})");
            if (own.Kind == LeftoverKind.Unproven) unproven ??= own.Reason;
            if (UntilOf(m.Get(UntilVar)) is { } t && (until is null || t > until)) until = t;
            if (!IsFollower(m) && (m.Session == m.Pid || FromNohup(m))) detached ??= m;
        }
        if (unproven is not null) return new(TreeStanding.Unproven, unproven);
        if (until > now) return new(TreeStanding.Detached, $"{root.Reason}; it was started for a time that is not over ({UntilVar})", until);
        if (until is not null) return new(TreeStanding.Clear, $"{root.Reason}, and so has the time it was started for");
        return detached is null
            ? new(TreeStanding.Clear, root.Reason)
            : new(TreeStanding.Detached, $"{root.Reason}; it was started to outlive it ({(detached.Session == detached.Pid ? "a session of its own" : "by nohup, or it ignores hang-ups")})");
    }

    /// <summary>Not ours for a reason of its own, and not merely because it says nothing (no markers, or none that can be read).</summary>
    private static bool HasOtherOwner(ProcFacts p, LeftoverContext ctx) =>
        p.Uid != ctx.Uid || p.Get(TerminalVar) is not null || OwnedElsewhere(p, ctx) is not null;

    /// <summary>A date and a time, both: "08:00" alone would be read as today's, and be over when tomorrow's was meant.</summary>
    internal static DateTimeOffset? UntilOf(string? said) =>
        said is { Length: >= 16 } text && text[4] == '-' && text[10] == 'T' && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>
    /// Started through nohup. The ignored signal alone does not show it: node, and so npm, sets its signals back when it starts.
    /// The shell that ran nohup names it in <c>_</c>, which nohup hands on.
    /// </summary>
    private static bool FromNohup(ProcFacts p) => p.IgnoresHangup || Path.GetFileName(p.Get(LastCommandVar)) == "nohup";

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
        if (OwnedElsewhere(p, ctx) is { } owner) return new(LeftoverKind.NotOurs, owner, terminal);

        var session = p.Get(AgentSessionVar);
        if (ctx.LiveTerminalPids.Contains(p.Pid)) return new(LeftoverKind.Live, "a running terminal", terminal, session);
        if (UnderLiveTerminal(p, ctx)) return new(LeftoverKind.Live, "under a running terminal", terminal, session);
        if (IsUnread(p, ctx)) return new(LeftoverKind.Ended, "its parent is gone and nobody reads its output", terminal, session, Unread: true);

        string ended;
        if (p.Get(AgentPidVar) is { } agentText)
        {
            if (!int.TryParse(agentText, out var agentPid) || agentPid <= 1)
                return new(LeftoverKind.Unproven, "its agent marker is unreadable", terminal, session);
            if (AgentRunning(agentPid, p, ctx)) return new(LeftoverKind.Live, "its agent is running", terminal, session);
            ended = $"its agent (pid {agentPid}) has ended";
        }
        else if (ctx.LiveTerminals.Contains(terminal)) return new(LeftoverKind.Live, "its terminal is running", terminal, session);
        else if (ctx.EndedTerminals.Contains(terminal)) ended = "its terminal has ended";
        else switch (ctx.FateOf(terminal))
        {
            case TerminalFate.Open: return new(LeftoverKind.Live, "its terminal is running, though not under this server", terminal, session);
            case TerminalFate.Ended: ended = "its terminal, one of an earlier server's, has ended"; break;
            default: return new(LeftoverKind.Unproven, "its terminal is not one this server knows, so nothing shows that it ended", terminal, session);
        }
        return new(LeftoverKind.Ended, ended, terminal, session);
    }

    /// <summary>
    /// Who else owns the process, or null: a tman run or hold that is not over, a container, by marker or by cgroup unit. The
    /// daemon's own cgroup is not evidence: a daemon tman started puts every terminal it spawns in tman's scope.
    /// </summary>
    private static string? OwnedElsewhere(ProcFacts p, LeftoverContext ctx)
    {
        bool Over(string run) => ctx.RunOver(run, p.Get(TmanStoreVar));
        foreach (var v in OwnedElsewhereVars)
            if (p.Get(v) is { } run && !Over(run)) return "owned by tman";
        var name = Path.GetFileName(p.Name);
        if (ContainerClients.Contains(name)) return "a container's";
        if (OwnServers.Any(o => name.StartsWith(o, StringComparison.Ordinal) || (p.Args.Count > 0 && Path.GetFileName(p.Args[0]).StartsWith(o, StringComparison.Ordinal))))
            return "a BeagleTerm server";
        if (p.Cgroup is not { } cg || cg == ctx.OwnCgroup) return null;
        var unit = cg[(cg.LastIndexOf('/') + 1)..];
        if (unit.StartsWith(TmanUnit, StringComparison.Ordinal)) return Over(Path.GetFileNameWithoutExtension(unit)[TmanUnit.Length..]) ? null : "owned by tman";
        if (unit.Contains("hold", StringComparison.Ordinal)) return "a hold's";
        if (cg.Contains("docker", StringComparison.Ordinal) || cg.Contains("containerd", StringComparison.Ordinal)
            || cg.Contains("libpod", StringComparison.Ordinal) || cg.Contains("/lxc", StringComparison.Ordinal))
            return "a container's";
        return null;
    }

    /// <summary>Whether the agent with that pid is the one that started <paramref name="p"/>: alive and no younger than it.</summary>
    internal static bool AgentRunning(int agentPid, ProcFacts p, LeftoverContext ctx) =>
        ctx.Lookup(agentPid) is { } agent ? agent.StartTicks <= p.StartTicks : ctx.Unreadable(agentPid);

    internal static bool IsFollower(ProcFacts p)
    {
        var name = Path.GetFileName(p.Name);
        if (Followers.Contains(name)) return true;
        // An agent's tool shell: Claude Code runs every Bash call as `bash -c source <…/shell-snapshots/snapshot-…> …`.
        return name is "bash" or "sh" or "zsh"
            && p.Args.Count >= 2 && p.Args[0] == "-c" && p.Args[1].Contains("/shell-snapshots/snapshot-", StringComparison.Ordinal);
    }

    /// <summary>
    /// A follower that init or a subreaper adopted, whose output nobody can read, and which nothing but such followers feeds.
    /// The host is asked last: only of the few that fit.
    /// </summary>
    private static bool IsUnread(ProcFacts p, LeftoverContext ctx) =>
        IsAdoptedFollower(p, ctx) && ctx.OutputIsUnread(p.Pid) && FedByFollowersOnly(p, ctx, 0);

    private static bool FedByFollowersOnly(ProcFacts p, LeftoverContext ctx, int depth) =>
        depth < MaxDepth && ctx.InputWriters(p.Pid) is { } writers
        && writers.All(w => w != p.Pid && ctx.Lookup(w) is { } from && from.Uid == ctx.Uid && OwnedElsewhere(from, ctx) is null
            && IsAdoptedFollower(from, ctx) && FedByFollowersOnly(from, ctx, depth + 1));

    private static bool IsAdoptedFollower(ProcFacts p, LeftoverContext ctx)
    {
        var name = Path.GetFileName(p.Name);
        if (!StreamFollowers.Contains(name)) return false;
        // tee writes the files it names too, whoever reads its output.
        if (name == "tee" && p.Args.Any(a => !a.StartsWith('-'))) return false;
        // Stricter than IsAdopter: a parent that merely may have adopted it is a living parent here.
        return p.ParentPid <= 1 || (ctx.Lookup(p.ParentPid) is { } parent
            && (Adopters.Contains(Path.GetFileName(parent.Name)) || parent.StartTicks > p.StartTicks));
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
