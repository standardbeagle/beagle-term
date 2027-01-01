using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Leftovers;

/// <summary>What happened when a leftover was signalled.</summary>
internal enum SignalOutcome { Sent, Gone, NotSame, Failed }

/// <summary>The host operations the watch needs, so every decision is tested on a fake process table.</summary>
internal interface ILeftoverHost
{
    uint Uid { get; }

    /// <summary>The daemon's own cgroup path (<c>0::/…</c>), or null.</summary>
    string? OwnCgroup { get; }

    /// <summary>
    /// The process table: pid, parent, name, arguments, processor time. The shared one (<see cref="AgentProcessDetector.SharedSnapshot"/>),
    /// or, <paramref name="fresh"/>, one taken now, for the look right before a signal.
    /// </summary>
    IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot(bool fresh = false);

    /// <summary>The rest of what <see cref="LeftoverRules"/> needs about one process; null when it is gone or unreadable.</summary>
    ProcFacts? Read(AgentProcessDetector.ProcInfo info);

    /// <summary>Resident memory in bytes, or 0.</summary>
    long RssBytes(int pid);

    /// <summary>Signals the process only if it is still the one that started at <paramref name="startTicks"/>.</summary>
    SignalOutcome Signal(int pid, ulong startTicks, int signal);

    bool IsAlive(int pid, ulong startTicks);

    /// <summary>Whether any of them has an established network connection, or may have one that cannot be seen. Listening is not being connected.</summary>
    bool MayBeConnected(IReadOnlyCollection<int> pids);

    /// <summary>Whether its standard output is a pipe that no process holds open for reading. False when that cannot be told.</summary>
    bool OutputIsUnread(int pid);

    /// <summary>
    /// Answers, for one look at the host, which processes can write into the pipe that is a process's standard input: none when its input
    /// is no pipe or nobody writes, null when that cannot be told.
    /// </summary>
    Func<int, IReadOnlyCollection<int>?> InputWriters();
}

/// <summary>One leftover as the RPC, the CLI and the MCP tool show it.</summary>
/// <param name="Kind">
/// What becomes of its whole tree: <c>clear</c> is ended after the grace; <c>detached</c> was meant to outlive its owner and is
/// left alone while it works; <c>unproven</c> is left alone, because nothing shows that its owner ended.
/// </param>
/// <param name="Root">The topmost leftover of its tree.</param>
internal sealed record LeftoverEntry(
    int Pid, string Command, string Kind, string Reason, string? Terminal, string? AgentSession,
    long RssBytes, double ForSeconds, int Root = 0);

/// <summary>One process the server ended: whose it was (<paramref name="Terminal"/>, <paramref name="AgentSession"/>), what proved it over, and when.</summary>
/// <param name="Command">The command's name, never its arguments: this is kept, logged and handed on.</param>
internal sealed record ReapedEntry(int Pid, string Command, string Signal, string Reason, string? Terminal, string? AgentSession, long RssBytes,
    DateTimeOffset At);

/// <summary>What a server hands its successor in a live upgrade: the terminals it saw end, and what it ended.</summary>
internal sealed record HandedLeftovers(List<string> EndedTerminals, List<ReapedEntry> Ended);

/// <summary>
/// Finds the leftover processes of the server's own terminals and their agents, and ends the provable ones by itself. The
/// ownership rule is <see cref="LeftoverRules"/>; the mode, the settings file and the periodic pass are the <see cref="HostDuty"/>'s:
///
/// <list type="bullet">
/// <item>It judges nothing while the server does not know which terminals run (<see cref="HostDuty.Settled"/>): while it hands them
/// over, and until it has taken over its predecessor's or a crashed one's. That is asked after the terminals are read, and again
/// before each tree is signalled.</item>
/// <item>A sweep every <see cref="Interval"/> reads the SHARED process table the activity poll already takes and reads
/// <c>/proc</c> facts (uid, start time, a few environment markers, cgroup) once per new process — one it has
/// seen is read again only in a leftover tree, so a sweep costs the table plus what changed plus the leftovers.</item>
/// <item>Leftovers are judged and ended as whole trees (<see cref="LeftoverRules.JudgeTree"/>). A tree with a running agent, an open
/// terminal or other live work in it is refused on every path, a named pid too.</item>
/// <item>A clear tree must have been one for <see cref="Grace"/> before it is ended — except one whose
/// terminal ended just now (<see cref="OnTerminalEnded"/>), which is swept at once with no grace, and a follower that nobody
/// reads, whose grace is <see cref="UnreadGrace"/>.</item>
/// <item>A detached tree becomes clear after <see cref="IdleFor"/> without processor time and without an established connection.</item>
/// <item>Ending is SIGTERM, then SIGKILL after <see cref="KillAfter"/>. The tree is judged again on a fresh table first, and each signal
/// goes through a pidfd opened and checked against the process's start time, so a reused pid is never signalled. Each is logged
/// with its owner, the proof and the command's name, and kept (<see cref="Ended"/>); one quiet notice says what was done.</item>
/// <item>A terminal that runs <see cref="ManyEqual"/> processes with one command line is told so (<see cref="Tell"/>), at most every
/// <see cref="TellAgainAfter"/>. Nothing is ended for being many.</item>
/// <item>Nobody is asked. What cannot be proven is a fault of BeagleTerm's: it is left alone and handed to <see cref="Unproven"/>.</item>
/// </list>
/// </summary>
internal sealed class LeftoverWatch : IDisposable
{
    internal const string EnvVar = "BEAGLE_LEFTOVERS";
    /// <summary>Short enough for <see cref="UnreadGrace"/>. The table is the one the activity poll takes anyway, every few seconds.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);
    /// <summary>
    /// A healthy pipeline that is hung up can have a follower without parent and reader for a moment. Measured on 31 Dec 2026, 300
    /// shutdowns on 8 cores at a load above 50: 88 ms at most, and 183 ms for the whole shutdown. Shorter than
    /// <see cref="Interval"/>, so what one sweep finds the next one ends.
    /// </summary>
    internal static readonly TimeSpan UnreadGrace = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan IdleFor = TimeSpan.FromMinutes(30);
    /// <summary>The most one look adds to a tree's idle time: a computer that slept saw nothing in between.</summary>
    internal static readonly TimeSpan MaxIdleStep = TimeSpan.FromMinutes(2);
    /// <summary>How old the look at a tree may be when it is signalled: many trees that go together share one.</summary>
    internal static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(1);
    /// <summary>When an unproven tree that still runs is handed on again: the list it goes to forgets.</summary>
    internal static readonly TimeSpan SayAgainAfter = TimeSpan.FromHours(12);
    internal static readonly TimeSpan KillAfter = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan EndedSweepDelay = TimeSpan.FromSeconds(2);
    /// <summary>For how long what an ended terminal left is ended without the grace.</summary>
    internal static readonly TimeSpan JustEndedFor = TimeSpan.FromMinutes(1) + EndedSweepDelay;
    /// <summary>How many processes with one command line are too many for one terminal. The most any agent of a busy computer had in ten
    /// minutes on 31 Dec 2026 was 20 (looked at every 3 seconds); the shell that overloaded it left 169.</summary>
    internal const int ManyEqual = 50;
    internal static readonly TimeSpan TellAgainAfter = TimeSpan.FromHours(1);
    internal const int MaxEnded = 4096;
    internal const int MaxKept = 1024;
    internal const int MaxHistory = 200;
    internal const int MaxReapPerSweep = 256;
    private const int SigTerm = 15, SigKill = 9;

    private readonly ILeftoverHost _host;
    private readonly TimeProvider _time;
    private readonly Func<IReadOnlySet<string>> _liveTerminals;
    private readonly Func<IReadOnlySet<int>> _liveTerminalPids;
    private readonly HostDuty _duty;
    private readonly string _instance;
    private readonly Lock _gate = new();
    /// <summary>Over what is known of terminals, and nothing slow: a terminal's exit takes it. Inside <see cref="_gate"/> when both are held.</summary>
    private readonly Lock _terminals = new();
    private readonly Dictionary<int, ProcFacts?> _facts = [];
    private readonly Dictionary<(int Pid, ulong Start), (TreeStanding Standing, DateTimeOffset At)> _since = [];
    private readonly Dictionary<(int Pid, ulong Start), Idling> _idling = [];
    private readonly HashSet<string> _ended = new(StringComparer.Ordinal);
    private readonly Queue<string> _endedOrder = new();
    private readonly Dictionary<string, DateTimeOffset> _endedAt = new(StringComparer.Ordinal);
    private readonly HashSet<(int Pid, ulong Start)> _kept = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private readonly Dictionary<((int Pid, ulong Start) Root, TreeStanding Standing), DateTimeOffset> _said = [];
    private readonly Queue<ReapedEntry> _history = new();
    /// <summary>The equal processes of one terminal at the last look, where there are many.</summary>
    private List<EqualProcesses> _many = [];
    private readonly Dictionary<(string Terminal, string CommandLine), DateTimeOffset> _told = [];
    private bool _questionWithdrawn;

    public LeftoverWatch(ILeftoverHost host, Func<IReadOnlySet<string>> liveTerminals, Func<IReadOnlySet<int>> liveTerminalPids,
        string? instance = null, string? settingsPath = null, TimeProvider? time = null, string? envMode = null,
        Func<bool>? settled = null)
    {
        _host = host;
        _liveTerminals = liveTerminals;
        _liveTerminalPids = liveTerminalPids;
        _instance = BeagleTermPaths.Normalize(instance ?? BeagleTermPaths.InstanceName);
        _time = time ?? TimeProvider.System;
        _duty = new HostDuty("leftover", HostDutyMode.Auto, envMode, settingsPath, _time, settled) { AddSettings = AddOwn };
        foreach (var k in ReadKept(_duty.Saved)) _kept.Add(k);
        foreach (var id in ReadSeen(_duty.Saved)) NoteSeen(id);
    }

    /// <summary>The host notices that show what the watch did (null: log only).</summary>
    public Posts.HostNotices? Notices { get; set; }

    /// <summary>What the server can find out about a terminal it neither runs nor saw end. Default: nothing.</summary>
    public Func<string, TerminalFate>? FateOf { get; set; }

    /// <summary>Whether a tman run or hold has ended (<see cref="LeftoverContext.RunOver"/>). Default: not known to.</summary>
    public Func<string, string?, bool>? RunOver { get; set; }

    /// <summary>
    /// Reads what is on record, once for each look, and answers from it why the processes a terminal left may not be ended
    /// (<see cref="Lifetimes.LifetimeKeeper.WhyKeptNow"/>). Default: nothing is on record.
    /// </summary>
    public Func<Func<string?, IReadOnlyCollection<int>, string?>>? RecordsNow { get; set; }

    /// <summary>Terminals that ran under a server before this one, as far as others know of them.</summary>
    public void NoteFound(string processId) { lock (_terminals) NoteSeen(processId); }

    /// <summary>Told of each tree whose owner could not be proven, and again every <see cref="SayAgainAfter"/> while it runs, for whoever looks after BeagleTerm: never a question to the user.</summary>
    public Action<LeftoverEntry>? Unproven { get; set; }

    /// <summary>Sends a terminal of this server a message from BeagleTerm: its id, the text. True when it landed. Default: nobody is told.</summary>
    public Func<string, string, CancellationToken, Task<bool>>? Tell { get; set; }

    /// <summary>What this server and those before it in its live upgrades ended, newest last.</summary>
    public IReadOnlyList<ReapedEntry> Ended { get { lock (_gate) return [.. _history]; } }

    /// <summary>Set when <see cref="EnvVar"/> fixes the mode: <see cref="SetModeAsync"/> then refuses.</summary>
    public bool PinnedByEnvironment => _duty.PinnedByEnvironment;

    public HostDutyMode Mode => _duty.Mode;

    /// <summary>Changes the mode and saves it for this instance. False when the environment pins it.</summary>
    public Task<bool> SetModeAsync(HostDutyMode mode, CancellationToken ct = default) => _duty.SetModeAsync(mode, ct);

    /// <summary>
    /// Beside the mode in the settings file: the roots a person chose to keep when the server still asked, and the terminals seen
    /// here, so that a server that starts after a crash knows whose the ones are that are gone.
    /// </summary>
    private void AddOwn(JsonObject settings)
    {
        lock (_gate)
            settings["kept"] = new JsonArray([.. _kept.Select(k => new JsonObject { ["pid"] = k.Pid, ["start"] = k.Start })]);
        lock (_terminals)
            settings["terminals"] = new JsonArray([.. _seenOrder.Select(id => (JsonNode)id)]);
    }

    private static IEnumerable<string> ReadSeen(JsonElement saved) =>
        saved.TryGetProperty("terminals", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(id => id.Length is > 0 and <= 256).TakeLast(MaxEnded)
            : [];

    /// <summary>Whether it was a terminal of this server or, as far as saved, of one before it.</summary>
    public bool HasSeen(string processId) { lock (_terminals) return _seen.Contains(processId); }

    // Under _terminals, or while constructing.
    private bool NoteSeen(string processId)
    {
        if (!_seen.Add(processId)) return false;
        _seenOrder.Enqueue(processId);
        while (_seenOrder.Count > MaxEnded) _seen.Remove(_seenOrder.Dequeue());
        return true;
    }

    /// <summary>Saves the terminals that run or ended here since the last time, at most once a sweep.</summary>
    private async Task SaveSeenAsync(CancellationToken ct)
    {
        var live = _liveTerminals();
        var changed = false;
        lock (_terminals)
            foreach (var id in _endedOrder.Concat(live)) changed |= NoteSeen(id);
        if (changed) await _duty.SaveAsync(ct).ConfigureAwait(false);
    }

    private static IEnumerable<(int, ulong)> ReadKept(JsonElement saved)
    {
        if (!saved.TryGetProperty("kept", out var kept) || kept.ValueKind != JsonValueKind.Array) yield break;
        foreach (var e in kept.EnumerateArray().Take(MaxKept))
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var p)
                && e.TryGetProperty("start", out var st) && st.TryGetUInt64(out var s) && p > 1)
                yield return (p, s);
    }

    /// <summary>Starts the periodic sweep. The real daemon only: never an in-process test daemon.</summary>
    public void Start() => _duty.Start(Interval, SweepAsync);

    /// <summary>
    /// A terminal of this daemon ended: remember it (its orphans are then provably its leftovers) and sweep shortly
    /// after, without the grace, for what it left. The delay lets the PTY's own hang-up end what it reaches first.
    /// </summary>
    public void OnTerminalEnded(string processId)
    {
        lock (_terminals)
        {
            NoteEnded(processId);
            _endedAt[processId] = _time.GetUtcNow();
        }
        if (!_duty.Started || Mode == HostDutyMode.Off) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(EndedSweepDelay, _time).ConfigureAwait(false);
                await SweepAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) { ServerLog.Log($"leftover: sweep after {processId} ended failed: {ex.GetType().Name}", "leftover"); }
        });
    }

    // Under _terminals.
    private void NoteEnded(string processId)
    {
        if (!_ended.Add(processId)) return;
        _endedOrder.Enqueue(processId);
        while (_endedOrder.Count > MaxEnded)
        {
            var old = _endedOrder.Dequeue();
            _ended.Remove(old);
            _endedAt.Remove(old);
        }
    }

    // Under _gate.
    private void Remember(ReapedEntry entry)
    {
        _history.Enqueue(entry);
        while (_history.Count > MaxHistory) _history.Dequeue();
    }

    /// <summary>What the next server needs to know of what this one saw.</summary>
    public HandedLeftovers Export()
    {
        lock (_gate)
            lock (_terminals) return new([.. _endedOrder], [.. _history]);
    }

    public void Import(HandedLeftovers handed)
    {
        lock (_terminals)
            foreach (var id in handed.EndedTerminals.TakeLast(MaxEnded)) NoteEnded(id);
        lock (_gate)
        {
            foreach (var entry in handed.Ended.TakeLast(MaxHistory)) Remember(entry);
        }
    }

    /// <summary>The leftovers right now, of every kind, oldest first. Reads the table; ends nothing.</summary>
    public IReadOnlyList<LeftoverEntry> List() => Evaluate().SelectMany(t => t.Members.Select(m => EntryOf(t, m))).ToList();

    /// <summary>
    /// One sweep: evaluate, and in auto mode end the clear trees whose grace has passed (or whose terminal just ended).
    /// Returns what it ended.
    /// </summary>
    public Task<IReadOnlyList<ReapedEntry>> SweepAsync(CancellationToken ct) => _duty.AloneAsync(async () =>
    {
        var trees = Evaluate();
        if (!_duty.Settled) return [];
        if (!_questionWithdrawn)
        {
            // The server before this one may have put its question up after this one started.
            _questionWithdrawn = true;
            Notices?.WithdrawLeftoverQuestion();
        }
        await SaveSeenAsync(ct).ConfigureAwait(false);
        SayNew(trees);
        await TellOfManyAsync(ct).ConfigureAwait(false);
        if (Mode != HostDutyMode.Auto) return [];
        return await ReapAsync(trees.Where(Due), Due, null, ct).ConfigureAwait(false);
    }, ct);

    /// <summary>
    /// A person's (or an operator's) explicit clean-up: the clear trees now, or exactly the listed pids among the current
    /// leftovers, detached ones included — the person decided. A pid that is no leftover, is in a tree with live work, or whose
    /// owner is unproven is skipped and said.
    /// </summary>
    public Task<(IReadOnlyList<ReapedEntry> Reaped, IReadOnlyList<int> Skipped)> ReapNowAsync(IReadOnlyCollection<int>? pids, CancellationToken ct) =>
        _duty.AloneAsync<(IReadOnlyList<ReapedEntry>, IReadOnlyList<int>)>(async () =>
    {
        var trees = Evaluate();
        if (pids is not { Count: > 0 })
        {
            static bool Clear(Tree t) => t.Verdict.Standing == TreeStanding.Clear;
            return (await ReapAsync(trees.Where(Clear), Clear, null, ct).ConfigureAwait(false), []);
        }
        bool Named(Tree t) => t.Verdict.Standing is TreeStanding.Clear or TreeStanding.Detached && t.Members.Any(m => pids.Contains(m.Pid));
        var reaped = await ReapAsync(trees.Where(Named), Named, pids, ct).ConfigureAwait(false);
        return (reaped, pids.Except(reaped.Select(r => r.Pid)).ToList());
    }, ct);

    /// <summary>A leftover and everything under it, the topmost first.</summary>
    private sealed record Tree((int Pid, ulong Start) Key, IReadOnlyList<ProcFacts> Members, LeftoverVerdict Owner, TreeVerdict Verdict, DateTimeOffset Since);

    /// <summary>Processes of one terminal with the same command line.</summary>
    private sealed record EqualProcesses(string Terminal, string CommandLine, IReadOnlyList<ProcFacts> Processes);

    /// <summary>How long a detached tree has done nothing, as far as this server saw.</summary>
    private sealed record Idling(long Cpu, HashSet<int> Pids, DateTimeOffset At, TimeSpan For);

    private bool Due(Tree t) => t.Verdict.Standing == TreeStanding.Clear
        && (t.Since + (t.Owner.Unread ? UnreadGrace : Grace) <= _time.GetUtcNow() || TerminalJustEnded(t.Owner.Terminal));

    /// <summary>The leftover trees without live work in them, oldest first; none while the server is not settled.</summary>
    private List<Tree> Evaluate(bool fresh = false)
    {
        var now = _time.GetUtcNow();
        var table = _host.Snapshot(fresh);
        var byPid = new Dictionary<int, AgentProcessDetector.ProcInfo>(table.Count);
        foreach (var p in table) byPid[p.Pid] = p;
        var whyKept = RecordsNow?.Invoke(); // files: not under the lock

        lock (_gate)
        {
            // O(changed): a process seen before keeps its facts (its parent is refreshed from the table, the one field that
            // moves when it is orphaned); only a new pid, one whose command changed (a reused pid), or one that could not be
            // read is read.
            foreach (var pid in _facts.Keys.Where(k => !byPid.ContainsKey(k)).ToList()) _facts.Remove(pid);
            foreach (var p in table)
            {
                if (_facts.TryGetValue(p.Pid, out var known) && known is not null && known.Name == p.Name && known.Args.SequenceEqual(p.Args))
                {
                    if (known.ParentPid != p.ParentPid) _facts[p.Pid] = known with { ParentPid = p.ParentPid };
                    continue;
                }
                _facts[p.Pid] = _host.Read(p);
            }

            var openTerminals = _facts.Values.Where(f => f is { IsOpenTerminal: true }).Select(f => f!.Get(LeftoverRules.TerminalVar))
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            HashSet<string> endedHere;
            lock (_terminals) endedHere = new(_ended, StringComparer.Ordinal);
            var fates = new Dictionary<string, TerminalFate>(StringComparer.Ordinal);
            var liveTerminals = _liveTerminals();
            var ctx = new LeftoverContext
            {
                Uid = _host.Uid,
                OwnCgroup = _host.OwnCgroup,
                Instance = _instance,
                LiveTerminals = liveTerminals,
                LiveTerminalPids = _liveTerminalPids(),
                EndedTerminals = endedHere,
                Lookup = pid => _facts.TryGetValue(pid, out var f) ? f : null,
                RunOver = RunOver ?? (static (_, _) => false),
                OutputIsUnread = _host.OutputIsUnread,
                InputWriters = _host.InputWriters(),
                Unreadable = pid => _facts.TryGetValue(pid, out var f) && f is null,
                FateOf = id =>
                {
                    if (openTerminals.Contains(id)) return TerminalFate.Open;
                    if (!fates.TryGetValue(id, out var fate)) fates[id] = fate = FateOf?.Invoke(id) ?? TerminalFate.Unknown;
                    return fate;
                },
            };
            // Asked after the terminals were read: a server that has handed them over, or has not taken them yet, knows none, so
            // every session would look left over. Nothing seen meanwhile counts towards a grace.
            _many = [];
            if (!_duty.Settled) return [];

            var children = table.ToLookup(p => p.ParentPid, p => p.Pid);
            var trees = new List<Tree>();
            var seen = new HashSet<(int, ulong)>();
            var roots = new HashSet<int>();
            var equal = new Dictionary<(string Terminal, string CommandLine), List<ProcFacts>>();
            foreach (var facts in _facts.Values)
            {
                if (facts is null || facts.Pid == Environment.ProcessId) continue;
                var verdict = LeftoverRules.Judge(facts, ctx);
                if (verdict is { Kind: not LeftoverKind.NotOurs, Terminal: { } terminal } && liveTerminals.Contains(terminal))
                {
                    var line = (terminal, string.Join('\0', facts.Args.Prepend(facts.Name)));
                    if (!equal.TryGetValue(line, out var same)) equal[line] = same = [];
                    same.Add(facts);
                }
                // One that has exited stays in the table until its parent collects it; it is nobody's leftover any more.
                if (!verdict.IsLeftover || !_host.IsAlive(facts.Pid, facts.StartTicks)) continue;
                var root = verdict.Root ?? facts.Pid;
                if (!roots.Add(root)) continue;
                if (MembersOf(root, children, byPid) is not { Count: > 0 } members || members.Any(m => _kept.Contains(KeyOf(m)))) continue;
                var owner = LeftoverRules.Judge(members[0], ctx) is { IsLeftover: true } own ? own : verdict;
                var tree = LeftoverRules.JudgeTree(owner, members, ctx, now);
                if (tree.Standing == TreeStanding.Live) continue;
                // What is on record comes before what the processes look like.
                if (whyKept?.Invoke(owner.Terminal, [.. members.Select(m => m.Pid)]) is not null) continue;
                var key = KeyOf(members[0]);
                if (tree is { Standing: TreeStanding.Detached, Until: null } && IdleTime(key, members, byPid, now) >= IdleFor)
                    tree = new(TreeStanding.Clear, $"{tree.Reason}, and has done nothing for {IdleFor.TotalMinutes:0} minutes");
                foreach (var m in members)
                {
                    seen.Add(KeyOf(m));
                    if (!_since.TryGetValue(KeyOf(m), out var s) || s.Standing != tree.Standing) _since[KeyOf(m)] = (tree.Standing, now);
                }
                trees.Add(new(key, members, owner, tree, _since[key].At));
            }
            foreach (var gone in _since.Keys.Where(k => !seen.Contains(k)).ToList()) _since.Remove(gone);
            foreach (var gone in _idling.Keys.Where(k => !seen.Contains(k)).ToList()) _idling.Remove(gone);
            bool Gone((int Pid, ulong Start) k) => !_facts.TryGetValue(k.Pid, out var f) || (f is not null && f.StartTicks != k.Start);
            _kept.RemoveWhere(Gone);
            foreach (var gone in _said.Keys.Where(k => Gone(k.Root)).ToList()) _said.Remove(gone);
            _many = [.. equal.Where(e => e.Value.Count >= ManyEqual)
                .Select(e => new EqualProcesses(e.Key.Terminal, e.Key.CommandLine, e.Value.Where(p => _host.IsAlive(p.Pid, p.StartTicks)).ToList()))
                .Where(e => e.Processes.Count >= ManyEqual)];
            trees.Sort((a, b) => a.Since.CompareTo(b.Since));
            return trees;
        }
    }

    /// <summary>
    /// The living processes of a tree, its top first; null when one of them could not be read, or is another process than the one seen
    /// before: then the tree is not judged now. Each is read again: a process can detach itself, or lose its terminal, long after it started.
    /// </summary>
    private List<ProcFacts>? MembersOf(int root, ILookup<int, int> children, Dictionary<int, AgentProcessDetector.ProcInfo> table)
    {
        var members = new List<ProcFacts>();
        var visited = new HashSet<int> { root };
        var next = new Queue<int>(visited);
        while (next.TryDequeue(out var pid))
        {
            if (!_facts.TryGetValue(pid, out var facts) || facts is null) return null;
            if (_host.IsAlive(pid, facts.StartTicks))
            {
                if (_host.Read(table[pid]) is not { } current || current.StartTicks != facts.StartTicks) return null;
                members.Add(current);
            }
            foreach (var child in children[pid])
                if (visited.Add(child)) next.Enqueue(child);
        }
        return members;
    }

    private TimeSpan IdleTime((int, ulong) key, IReadOnlyList<ProcFacts> members, Dictionary<int, AgentProcessDetector.ProcInfo> table, DateTimeOffset now)
    {
        var pids = members.Select(m => m.Pid).ToHashSet();
        // Its own and its reaped children's; -1 when it cannot be read, and then nothing shows that it is idle.
        var ticks = members.Select(m => table[m.Pid].CpuTicks).ToList();
        var cpu = ticks.Sum();
        var idle = TimeSpan.Zero;
        if (_idling.TryGetValue(key, out var last) && last.Cpu == cpu && last.Pids.SetEquals(pids) && !ticks.Contains(-1) && !_host.MayBeConnected(pids))
        {
            var step = now - last.At;
            idle = last.For + (step > MaxIdleStep ? MaxIdleStep : step);
        }
        _idling[key] = new(cpu, pids, now, idle);
        return idle;
    }

    private static (int Pid, ulong Start) KeyOf(ProcFacts p) => (p.Pid, p.StartTicks);

    private bool TerminalJustEnded(string? terminal)
    {
        if (terminal is null) return false;
        lock (_terminals) return _endedAt.TryGetValue(terminal, out var at) && _time.GetUtcNow() - at <= JustEndedFor;
    }

    /// <summary>
    /// Ends trees, one after the other. Each is judged again right before, on a table no older than <see cref="FreshFor"/>: one that has got live work in it, is
    /// no longer <paramref name="wanted"/>, or is found by a server that began to hand over, is left alone.
    /// </summary>
    /// <param name="only">Of each tree, only these pids; null: all of it.</param>
    private async Task<IReadOnlyList<ReapedEntry>> ReapAsync(IEnumerable<Tree> chosen, Func<Tree, bool> wanted, IReadOnlyCollection<int>? only, CancellationToken ct)
    {
        var termed = new List<(Tree Tree, ProcFacts Facts, long Rss)>();
        var now = new Dictionary<(int, ulong), Tree>();
        DateTimeOffset? looked = null;
        foreach (var key in chosen.Select(t => t.Key).ToList())
        {
            if (termed.Count >= MaxReapPerSweep) break;
            if (looked is null || _time.GetUtcNow() - looked > FreshFor)
            {
                looked = _time.GetUtcNow();
                now = Evaluate(fresh: true).ToDictionary(t => t.Key);
            }
            if (!_duty.Settled) break;
            if (!now.TryGetValue(key, out var tree) || !wanted(tree)) continue;
            foreach (var m in tree.Members.Where(m => only is null || only.Contains(m.Pid)))
            {
                var rss = _host.RssBytes(m.Pid);
                if (_host.Signal(m.Pid, m.StartTicks, SigTerm) == SignalOutcome.Sent) termed.Add((tree, m, rss));
            }
        }
        if (termed.Count == 0) return [];
        var deadline = _time.GetUtcNow() + KillAfter;
        while (termed.Any(t => _host.IsAlive(t.Facts.Pid, t.Facts.StartTicks)) && _time.GetUtcNow() < deadline)
            await Task.Delay(TimeSpan.FromMilliseconds(200), _time, ct).ConfigureAwait(false);

        var reaped = new List<ReapedEntry>();
        foreach (var (tree, facts, rss) in termed)
        {
            var signal = "SIGTERM";
            if (_host.IsAlive(facts.Pid, facts.StartTicks))
            {
                if (!_duty.Settled || _host.Signal(facts.Pid, facts.StartTicks, SigKill) != SignalOutcome.Sent) continue;
                signal = "SIGKILL";
            }
            var entry = new ReapedEntry(facts.Pid, CommandLog.Name(facts.Command), signal, tree.Verdict.Reason, OwnerOf(tree, facts), SessionOf(tree, facts), rss,
                _time.GetUtcNow());
            reaped.Add(entry);
            lock (_gate) Remember(entry);
            ServerLog.Log($"leftover: ended pid={entry.Pid} ({signal}) terminal={entry.Terminal ?? "-"} agentSession={entry.AgentSession ?? "-"} "
                + $"rss={rss / 1024}KB reason=\"{entry.Reason}\" cmd=\"{CommandLog.Name(facts.Command)}\"", "leftover");
        }
        if (reaped.Count > 0)
        {
            ServerLog.Log($"leftover: ended {reaped.Count} process(es), {reaped.Sum(r => r.RssBytes) / 1024} KB", "leftover");
            Notices?.LeftoversReaped(reaped.Count, reaped.Sum(r => r.RssBytes), reaped.Select(r => $"pid {r.Pid} `{r.Command}` — {r.Reason}").ToList());
        }
        return reaped;
    }

    /// <summary>Tells each terminal with a great number of equal processes, before the host is overloaded, and again while it lasts. One that did not land is sent again at the next sweep.</summary>
    private async Task TellOfManyAsync(CancellationToken ct)
    {
        if (Tell is not { } tell) return;
        var now = _time.GetUtcNow();
        List<EqualProcesses> untold;
        lock (_gate)
        {
            foreach (var old in _told.Where(t => now - t.Value >= TellAgainAfter).Select(t => t.Key).ToList()) _told.Remove(old);
            untold = _many.Where(m => !_told.ContainsKey((m.Terminal, m.CommandLine))).ToList();
        }
        foreach (var many in untold)
        {
            // The name only: arguments can hold a secret, and mail is kept.
            var name = CommandLog.Program(many.Processes[0].Command);
            try
            {
                if (!await tell(many.Terminal, $"{many.Processes.Count} `{name}` processes with the same arguments run from this terminal. If you did not "
                    + "mean to have that many, stop what starts them and end those you started, by pid, before this computer is overloaded. "
                    + "BeagleTerm ends only the ones that are left over (`bctl procs leftover` lists them).", ct).ConfigureAwait(false)) continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // What is left over is ended all the same.
                ServerLog.Log($"leftover: terminal={many.Terminal} was not told of its equal processes: {ex.GetType().Name}", "leftover");
                continue;
            }
            lock (_gate) _told[(many.Terminal, many.CommandLine)] = now;
            ServerLog.Log($"leftover: told terminal={many.Terminal} of {many.Processes.Count} equal processes cmd=\"{name}\"", "leftover");
        }
    }

    /// <summary>Logs each tree once per standing, and hands on the ones that stayed unproven, twice a day while they run.</summary>
    private void SayNew(IReadOnlyList<Tree> trees)
    {
        var now = _time.GetUtcNow();
        foreach (var t in trees)
        {
            // One look may come between a terminal's end and the news of it.
            if (t.Verdict.Standing == TreeStanding.Unproven && t.Since + Grace > now) continue;
            lock (_gate)
            {
                if (_said.TryGetValue((t.Key, t.Verdict.Standing), out var last) && (t.Verdict.Standing != TreeStanding.Unproven || now - last < SayAgainAfter)) continue;
                _said[(t.Key, t.Verdict.Standing)] = now;
            }
            var entry = EntryOf(t, t.Members[0]);
            ServerLog.Log($"leftover: found pid={entry.Pid} (+{t.Members.Count - 1} under it) kind={entry.Kind} terminal={entry.Terminal ?? "-"} "
                + $"agentSession={entry.AgentSession ?? "-"} reason=\"{entry.Reason}\" cmd=\"{CommandLog.Name(entry.Command)}\"", "leftover");
            if (t.Verdict.Standing == TreeStanding.Unproven) Unproven?.Invoke(entry with { Command = CommandLog.Name(entry.Command) });
        }
    }

    private LeftoverEntry EntryOf(Tree t, ProcFacts m) => new(m.Pid, m.Command, t.Verdict.Standing.ToString().ToLowerInvariant(), t.Verdict.Reason,
        OwnerOf(t, m), SessionOf(t, m), _host.RssBytes(m.Pid), (_time.GetUtcNow() - t.Since).TotalSeconds, t.Key.Pid);

    private static string? OwnerOf(Tree t, ProcFacts m) => m.Get(LeftoverRules.TerminalVar) ?? t.Owner.Terminal;
    private static string? SessionOf(Tree t, ProcFacts m) => m.Get(LeftoverRules.AgentSessionVar) ?? t.Owner.AgentSession;

    public void Dispose() => _duty.Dispose();
}
