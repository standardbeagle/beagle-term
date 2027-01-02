namespace BeagleTerm.SessionServer;

/// <summary>
/// What an agent's hooks say is running right now: the tool calls of its own turn (<c>PreToolUse</c> to
/// <c>PostToolUse</c> / <c>PostToolUseFailure</c> / <c>PermissionDenied</c>, by <c>tool_use_id</c>), the subagents it started (<c>SubagentStart</c>
/// to <c>SubagentStop</c>, by <c>agent_id</c>), and when any hook of its — a subagent's tool call included — was last
/// heard. It is the evidence that silence on the screen is expected: a Bash call running a twenty-minute test suite
/// prints nothing through the agent, and a subagent's work happens off screen. <see cref="ActivityQuiet"/> reads it;
/// nothing here decides a state.
///
/// <para>
/// Bounded (<see cref="MaxTracked"/> of each): a hook stream is the agent's to send and a terminal's token is all it
/// takes, so a runaway one costs a bounded table. A tool whose end was never reported (Esc cancels a running tool
/// with no hook) is dropped by the turn's end (<see cref="TurnEnded"/>), or when the agent goes (<see cref="Gone"/>). A subagent
/// whose end was never reported (TaskStop ends one with no hook) is dropped by the agent's next full account of them
/// (<see cref="SubagentsAccounted"/>).
/// </para>
/// <para>
/// Order-tolerant: hooks of one event run in parallel and each is its own <c>bctl</c> process, so an end can
/// arrive before its start. An id that ended is remembered (a bounded tombstone) and a late start for it is ignored —
/// otherwise a tool would read as running until the turn ended. Every change is stamped with the hook's own time
/// (<see cref="Heard"/>), never older than one already heard.
/// </para>
/// Not thread-safe: the owner (<see cref="ManagedProcess"/>) calls it under its activity lock.
/// </summary>
internal sealed class AgentWork
{
    internal const int MaxTracked = 64;
    private const int MaxTombstones = 256;

    private readonly Dictionary<string, (string What, DateTime Since)> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string What, DateTime Since)> _subagents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ended = new(StringComparer.Ordinal);
    // Every subagent id a SubagentStart announced (bounded): what makes a hook's agent_id a subagent's.
    private readonly HashSet<string> _announced = new(StringComparer.Ordinal);
    private readonly Queue<string> _announcedOrder = new();
    private readonly Queue<string> _endedOrder = new();
    // When a subagent was last said to have ended (its SubagentStop, or the agent's own report), by id, bounded: a start
    // that fired before that is late news.
    private readonly Dictionary<string, DateTime> _subagentEnded = new(StringComparer.Ordinal);
    private readonly Queue<string> _subagentEndedOrder = new();

    // The agent's newest full account of its subagents: when its Stop fired, and whom it listed as running.
    private (DateTime At, IReadOnlyCollection<string> Running)? _account;

    // When the last turn ended and when the agent was last gone, by the hooks' own clock: a start fired before either
    // and landing after it is of a turn (or a session) that is over.
    private DateTime _turnEndedAt = DateTime.MinValue;
    private DateTime _goneAt = DateTime.MinValue;

    /// <summary>When a hook of this agent (or of a subagent of it) was last heard; null when none has been.</summary>
    public DateTime? LastHeardAt { get; private set; }

    public int ToolCount => _tools.Count;
    public int SubagentCount => _subagents.Count;

    /// <summary>Whether tool calls of its turn are open and each of them runs a command in a shell.</summary>
    public bool RunsOnlyCommands => _tools.Count > 0 && _tools.Values.All(t => t.What == "Bash");

    /// <summary>A hook was heard at <paramref name="at"/>: the agent is alive and doing something.</summary>
    public void Heard(DateTime at)
    {
        if (LastHeardAt is not { } was || at > was) LastHeardAt = at;
    }

    public void ToolStarted(string? id, string? tool, DateTime at)
    {
        Heard(at);
        if (string.IsNullOrEmpty(id) || _ended.Contains("t:" + id) || at < _turnEndedAt || at < _goneAt) return;
        if (_tools.Count >= MaxTracked && !_tools.ContainsKey(id)) return;
        _tools[id] = (Describe(tool, "a tool"), at);
    }

    public void ToolEnded(string? id, DateTime at)
    {
        Heard(at);
        if (string.IsNullOrEmpty(id)) return;
        _tools.Remove(id);
        Tombstone("t:" + id);
    }

    /// <summary>Whether SubagentStart announced this id (it may have ended since: its late hooks are still a subagent's).</summary>
    public bool WasAnnounced(string id) => _announced.Contains(id);

    /// <summary>
    /// Records <paramref name="id"/> as a subagent's without anything starting: the agent named it as one some other
    /// way than its SubagentStart (its Stop's <c>background_tasks</c> lists it as a running subagent), or a live upgrade
    /// handed it over. A hook carrying that agent_id is then never read as the terminal's own turn.
    /// </summary>
    public void Announce(string? id)
    {
        if (string.IsNullOrEmpty(id) || !_announced.Add(id)) return;
        _announcedOrder.Enqueue(id);
        while (_announcedOrder.Count > MaxTombstones) _announced.Remove(_announcedOrder.Dequeue());
    }

    public void SubagentStarted(string? id, string? type, DateTime at)
    {
        Heard(at);
        Announce(id);
        if (string.IsNullOrEmpty(id) || at < _goneAt) return;
        if (_subagentEnded.TryGetValue(id, out var over) && at <= over) return;
        if (_account is { } account && at < account.At && !account.Running.Contains(id)) return;
        if (_subagents.TryGetValue(id, out var run) && at < run.Since) return; // a newer run of it landed first
        if (_subagents.Count >= MaxTracked && !_subagents.ContainsKey(id)) return;
        _subagents[id] = (Describe(type, "a subagent"), at);
    }

    /// <summary>
    /// A subagent has ended by <paramref name="at"/>: its SubagentStop, or the agent's own report that lists it as ended (the
    /// word of a SubagentStop that was lost). One that began after that is another run of it — a subagent can be sent on
    /// under its id — and stays; one that began before it and lands after it (hooks are unordered) does not run.
    /// </summary>
    public void SubagentEnded(string? id, DateTime at)
    {
        Heard(at);
        if (string.IsNullOrEmpty(id)) return;
        if (!_subagentEnded.TryGetValue(id, out var was))
        {
            _subagentEndedOrder.Enqueue(id);
            while (_subagentEndedOrder.Count > MaxTombstones) _subagentEnded.Remove(_subagentEndedOrder.Dequeue());
        }
        if (at > was) _subagentEnded[id] = at;
        if (_subagents.TryGetValue(id, out var a) && a.Since <= at) _subagents.Remove(id);
    }

    /// <summary>
    /// The agent's own Stop, fired at <paramref name="at"/>, accounts for all its subagents: those it lists as <paramref name="running"/>
    /// run, and any other that began before it has ended, whether or not a hook said so. One that began in the same millisecond, or
    /// was sent on since, stays; the start of one that ended, landing after this, starts nothing.
    /// </summary>
    public void SubagentsAccounted(IReadOnlyCollection<string> running, DateTime at)
    {
        if (at < _account?.At) return;
        _account = (at, running);
        foreach (var id in _subagents.Where(a => a.Value.Since < at && !running.Contains(a.Key)).Select(a => a.Key).ToList()) _subagents.Remove(id);
    }

    /// <summary>
    /// The turn is over (Stop, Interrupt, a failed turn) or a new one began: no tool of the old turn is still running
    /// (a cancelled one sent no end). Subagents are not the turn's — a background agent outlives it — and stay.
    /// </summary>
    public void TurnEnded(DateTime at)
    {
        Heard(at);
        // A turn that ended before one already reported over (a Stop landing after the next UserPromptSubmit) clears
        // nothing of the turn after it.
        if (at < _turnEndedAt) return;
        _turnEndedAt = at;
        foreach (var id in _tools.Where(t => t.Value.Since <= at).Select(t => t.Key).ToList()) _tools.Remove(id);
    }

    /// <summary>The agent is gone (its session ended, or it left the process tree): nothing of it runs.</summary>
    public void Gone(DateTime? at = null)
    {
        if (at is { } g && g > _goneAt) _goneAt = g;
        _tools.Clear();
        _subagents.Clear();
        LastHeardAt = null;
    }

    /// <summary>What runs, the longest-running first — a tool before a subagent — or null when nothing does.</summary>
    public (string What, DateTime Since)? Running()
    {
        (string What, DateTime Since)? best = null;
        foreach (var t in _tools.Values)
            if (best is null || t.Since < best.Value.Since) best = t;
        if (best is not null) return best;
        foreach (var a in _subagents.Values)
            if (best is null || a.Since < best.Value.Since) best = a;
        return best;
    }

    internal IReadOnlyList<(string Id, string What, DateTime Since)> ToolsForHandover() =>
        _tools.Select(kv => (kv.Key, kv.Value.What, kv.Value.Since)).ToList();

    internal IReadOnlyList<(string Id, string What, DateTime Since)> SubagentsForHandover() =>
        _subagents.Select(kv => (kv.Key, kv.Value.What, kv.Value.Since)).ToList();

    /// <summary>Every subagent id announced, oldest first (bounded): what a live upgrade hands over so the adopter still
    /// knows whose hooks are a subagent's.</summary>
    internal IReadOnlyList<string> AnnouncedForHandover() => _announcedOrder.ToList();

    /// <summary>The subagents said to have ended, with when, oldest first (bounded): a start of one that
    /// fired before the upgrade and lands after it is still late news.</summary>
    internal IReadOnlyList<(string Id, DateTime At)> EndedSubagentsForHandover() =>
        _subagentEndedOrder.Where(_subagentEnded.ContainsKey).Select(id => (id, _subagentEnded[id])).ToList();

    /// <summary>The agent's newest full account of its subagents, or null: a start from before it can land after the upgrade too.</summary>
    internal (DateTime At, IReadOnlyCollection<string> Running)? AccountForHandover => _account;

    /// <param name="announced">The donor's announced subagent ids (<see cref="AnnouncedForHandover"/>). Without them every
    /// subagent started before the upgrade was a stranger to the adopter: its tool calls were taken for the main agent's
    /// (ProcessRpcHandler's <c>agentState</c>), and a terminal whose turn had ended with background agents running read
    /// as a live turn — no longer "working · background" — for as long as they ran.</param>
    internal void Restore(IEnumerable<(string Id, string What, DateTime Since)>? tools,
        IEnumerable<(string Id, string What, DateTime Since)>? subagents, DateTime? lastHeard, DateTime? turnEndedAt = null,
        IEnumerable<string>? announced = null, IEnumerable<(string Id, DateTime At)>? endedSubagents = null,
        (DateTime At, IReadOnlyCollection<string> Running)? account = null)
    {
        if (turnEndedAt is { } t0 && t0 > _turnEndedAt) _turnEndedAt = t0;
        foreach (var id in (announced ?? []).TakeLast(MaxTombstones)) Announce(id);
        foreach (var (id, what, since) in (tools ?? []).Take(MaxTracked))
            if (!string.IsNullOrEmpty(id)) _tools[id] = (Describe(what, "a tool"), since);
        foreach (var (id, what, since) in (subagents ?? []).Take(MaxTracked))
        {
            if (string.IsNullOrEmpty(id)) continue;
            // A running subagent is an announced one, whatever an older donor sent.
            Announce(id);
            _subagents[id] = (Describe(what, "a subagent"), since);
        }
        foreach (var (id, at) in (endedSubagents ?? []).TakeLast(MaxTombstones))
            if (!string.IsNullOrEmpty(id)) SubagentEnded(id, at);
        if (account is { } full) SubagentsAccounted(full.Running, full.At);
        if (lastHeard is { } h) Heard(h);
    }

    internal (DateTime TurnEndedAt, DateTime GoneAt) FloorsForHandover => (_turnEndedAt, _goneAt);

    private void Tombstone(string key)
    {
        if (!_ended.Add(key)) return;
        _endedOrder.Enqueue(key);
        while (_endedOrder.Count > MaxTombstones) _ended.Remove(_endedOrder.Dequeue());
    }

    private static string Describe(string? name, string fallback) =>
        OscSignals.Clean(name, 64) is { Length: > 0 } clean ? clean : fallback;
}

/// <summary>
/// One agent hook as <c>bctl activity hook</c> relays it (<c>process.reportActivity {event, toolUseId, toolName,
/// agentId, agentType}</c>): the Claude Code event that fired, and the ids it names. <paramref name="AgentId"/> is set
/// when the hook fired inside a subagent.
/// </summary>
internal sealed record AgentHook(string Event, string? ToolUseId, string? ToolName, string? AgentId, string? AgentType, DateTime At)
{
    /// <summary>The events the daemon reads; any other is ignored, so a newer agent's events cost nothing.</summary>
    internal static readonly IReadOnlySet<string> Events = new HashSet<string>(StringComparer.Ordinal)
    {
        "SessionStart", "SessionEnd", "UserPromptSubmit", "PreToolUse", "PostToolUse", "PostToolUseFailure",
        "PermissionDenied", "PermissionRequest", "Notification", "SubagentStart", "SubagentStop", "Stop", "StopFailure", "Interrupt",
    };

    /// <summary>A hook-supplied id or name, bounded and printable; null otherwise.</summary>
    internal static string? Id(string? value) =>
        value is { Length: > 0 and <= 128 } v && !v.Any(char.IsControl) ? v : null;
}
