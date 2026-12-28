using BeagleTerm.Utilities;
using System.Globalization;

namespace BeagleTerm.SessionServer;

/// <summary>The kinds of resume record. Every restart and restore of a terminal or agent chat reads one of these.</summary>
internal static class ResumeKinds
{
    /// <summary>An argv run again as given (OSC 7577's own shape): a terminal, or a <c>/claude</c> pipes chat.</summary>
    public const string Argv = "argv";
    /// <summary>An ACP agent's conversation, resumed by <c>session/load</c> (<c>acp.create {resumeAgentSessionId}</c>).</summary>
    public const string Acp = "acp";

    /// <summary>
    /// A kind resumed by the provider's conversation id. Only ACP now: a record of kind <c>copilot</c> (the removed
    /// Copilot SDK) is not valid and is ignored.
    /// </summary>
    public static bool IsAgent(string kind) => kind is Acp;
}

/// <summary>
/// A resume record: how a terminal's program, or an agent chat, is started again after the daemon that
/// ran it went away. The ONE thing restart and restore consume (docs/guides/ai-cli-hooks.md).
///
/// <para>
/// Kind <see cref="ResumeKinds.Argv"/> is OSC 7577's record: <see cref="Argv"/> element by element, run in
/// <see cref="Cwd"/>. It is either what the program itself reported (<see cref="Synthesized"/> false) or
/// what the daemon built from what it knew (a <c>/claude</c> chat's init message; a terminal whose argv
/// named its conversation — <see cref="ClaudeResumeArgv"/>). The agent kinds name the provider's own
/// conversation id (<see cref="AgentSessionId"/>), which their create RPC resumes; <see cref="Argv"/> is
/// empty for them.
/// </para>
/// </summary>
internal sealed record ResumeCommand(IReadOnlyList<string> Argv, string? Cwd)
{
    public string Kind { get; init; } = ResumeKinds.Argv;
    /// <summary>The provider's conversation id (agent kinds).</summary>
    public string? AgentSessionId { get; init; }
    /// <summary>The ACP agent's command line (kind <see cref="ResumeKinds.Acp"/>).</summary>
    public string? Command { get; init; }
    /// <summary>The model the chat ran, when known. Written only by the removed Copilot SDK surface; kept so an old record reads.</summary>
    public string? Model { get; init; }
    /// <summary>BeagleTerm built it; the program did not report it.</summary>
    public bool Synthesized { get; init; }

    public static ResumeCommand Agent(string kind, string agentSessionId, string? cwd, string? command = null, string? model = null) =>
        new([], cwd) { Kind = kind, AgentSessionId = agentSessionId, Command = command, Model = model, Synthesized = true };

    /// <summary>A record a restart can act on: an argv with a program, or an agent kind with its id.</summary>
    public bool IsValid => Kind switch
    {
        ResumeKinds.Argv => Argv.Count is > 0 and <= Osc7577.MaxArgs && !string.IsNullOrEmpty(Argv[0]),
        ResumeKinds.Acp => !string.IsNullOrEmpty(AgentSessionId) && AgentSessionId.Length <= 256,
        _ => false,
    };

    /// <summary>
    /// The record a restart acts on now. An ACP record of a Claude chat that ran through one of Claude's ACP adapters
    /// (which BeagleTerm no longer starts, <see cref="BeagleTerm.Acp.AcpAgentRegistry.IsClaude"/>) becomes the
    /// <c>/claude</c> chat that resumes the same conversation: the adapter's session id IS Claude Code's, so
    /// <c>claude --resume &lt;id&gt;</c> in the chat's directory continues it. Any other record is itself. One that
    /// cannot be carried over (an id that is not Claude's UUID) is kept as it was; its restart says why it is refused.
    /// </summary>
    public ResumeCommand ForCurrentLaunch()
    {
        if (Kind != ResumeKinds.Acp || string.IsNullOrWhiteSpace(Command) || string.IsNullOrEmpty(AgentSessionId)
            || !BeagleTerm.Acp.AcpService.LaunchesClaude(Command))
            return this;
        var argv = ClaudeTerminalToChat.ChatArgv(["claude"], AgentSessionId);
        return argv is null ? this : new ResumeCommand(argv, Cwd) { Synthesized = true };
    }

    public bool SameAs(ResumeCommand? other) =>
        other is not null && Kind == other.Kind && Cwd == other.Cwd && AgentSessionId == other.AgentSessionId
        && Command == other.Command && Model == other.Model && Synthesized == other.Synthesized
        && Argv.SequenceEqual(other.Argv, StringComparer.Ordinal);

    /// <summary>
    /// The wire shape (<c>resumable</c>, <c>resume</c>): <c>{ argv, cwd? }</c> for a program's own report
    /// (unchanged since OSC 7577 landed), plus <c>kind</c> / <c>synthesized</c> / the agent fields otherwise.
    /// </summary>
    public Dictionary<string, object> ToWire()
    {
        var wire = new Dictionary<string, object>(StringComparer.Ordinal);
        if (Kind != ResumeKinds.Argv) wire["kind"] = Kind;
        if (Argv.Count > 0) wire["argv"] = Argv;
        if (Cwd is not null) wire["cwd"] = Cwd;
        if (AgentSessionId is not null) wire["agentSessionId"] = AgentSessionId;
        if (Command is not null) wire["command"] = Command;
        if (Model is not null) wire["model"] = Model;
        if (Synthesized) wire["synthesized"] = true;
        return wire;
    }
}

/// <summary>
/// Whether this daemon keeps resume records at all. The spec: a terminal running as root or elevated
/// SHOULD NOT accept reports without the user's opt-in — and a record BeagleTerm synthesises is resumed
/// the same way, so it follows the same rule. <c>BEAGLE_RESUME_ALLOW_ELEVATED=1</c> is the opt-in.
/// </summary>
internal static class ResumePolicy
{
    public const string AllowElevatedEnvVar = "BEAGLE_RESUME_ALLOW_ELEVATED";

    public static bool ElevatedOptIn => Environment.GetEnvironmentVariable(AllowElevatedEnvVar) == "1";

    public static bool Allowed => !Environment.IsPrivilegedProcess || ElevatedOptIn;
}

/// <summary>A process as the host knows it: pid plus start time (a reused pid is another process).</summary>
internal readonly record struct ProcIdentity(int Pid, ulong Start);

/// <summary>What the host says about one pid: alive (with its parent and uid), gone, or unknowable.</summary>
internal readonly record struct ProcInfo(ProcIdentity Identity, int Parent, uint Uid);

internal interface IResumeProcessInspector
{
    /// <summary>True when owners can be verified on this host at all. False: no token is offered.</summary>
    bool Supported { get; }
    /// <summary>The daemon's own uid.</summary>
    uint CurrentUid { get; }
    /// <summary>Null when the pid is not running; throws <see cref="InvalidOperationException"/> when it cannot tell.</summary>
    ProcInfo? Inspect(int pid);
    /// <summary>The process's working directory, or null.</summary>
    string? Cwd(int pid);
}

/// <summary>
/// Owner verification from <c>/proc</c> (Linux). Elsewhere it is unsupported and the feature fails closed:
/// no token is put in the environment, so no program reports (macOS has no <c>/proc</c>, and a
/// <c>ps</c>-per-report walk is not worth it; Windows hosts reach this only as the local daemon, whose
/// terminals are ConPTY children that the spec's POSIX paths do not describe). A daemon running as
/// root does not offer it either: the spec says an elevated terminal SHOULD NOT accept reports.
/// </summary>
internal sealed class ProcResumeInspector : IResumeProcessInspector
{
    public static readonly ProcResumeInspector Instance = new();

    private ProcResumeInspector()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (ReadUid("/proc/self/status") is { } uid)
        {
            CurrentUid = uid;
            Supported = (uid != 0 || ResumePolicy.ElevatedOptIn) && Directory.Exists("/proc/self");
        }
    }

    public bool Supported { get; }
    public uint CurrentUid { get; }

    public ProcInfo? Inspect(int pid)
    {
        string stat;
        try { stat = File.ReadAllText($"/proc/{pid}/stat"); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception ex) { throw new InvalidOperationException("unreadable", ex); }
        // "pid (comm) state ppid …": comm may hold spaces and parens, so fields are counted after the LAST ')'.
        var close = stat.LastIndexOf(')');
        if (close < 0) throw new InvalidOperationException("malformed stat");
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // fields[0] = state (field 3), fields[1] = ppid (4), fields[19] = starttime (22).
        if (fields.Length < 20 || fields[0] == "Z"
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid)
            || !ulong.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            return fields.Length >= 1 && fields[0] == "Z" ? null : throw new InvalidOperationException("malformed stat");
        if (ReadUid($"/proc/{pid}/status") is not { } uid) return null;
        return new ProcInfo(new ProcIdentity(pid, start), ppid, uid);
    }

    public string? Cwd(int pid)
    {
        try { return new DirectoryInfo($"/proc/{pid}/cwd").ResolveLinkTarget(false)?.FullName; }
        catch { return null; }
    }

    private static uint? ReadUid(string statusPath)
    {
        try
        {
            foreach (var line in File.ReadLines(statusPath))
            {
                if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
                var parts = line[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                return parts.Length > 0 && uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
                    ? uid : null;
            }
        }
        catch { }
        return null;
    }
}

/// <summary>
/// One terminal's OSC 7577 state: its token, the reports its programs made, and the resume command
/// they add up to. The daemon is the one judge of what that command is (decisions live once, in the
/// daemon); the GUI is only told the result, through <see cref="ProgramResumeStore"/>.
///
/// <para>Rules, from the spec and the reference implementation:</para>
/// <list type="bullet">
/// <item>A report is framed from raw output and authenticated with the token (<see cref="Osc7577"/>).</item>
/// <item>Its owner pid must be a live descendant of the terminal's root process with the daemon's uid
/// (and not the root's pid reused). An owner that cannot be verified is a rejection.</item>
/// <item>A report older than the last accepted one for the same pid is ignored.</item>
/// <item>A rejection, a <c>clear=1</c>, and the owner exiting (after a <see cref="ExitGrace"/>) remove that
/// owner's record. A daemon going down removes nothing — what a restart keeps is the record.</item>
/// <item>Of several records, an ancestor's beats its descendant's; otherwise the latest wins.</item>
/// <item>A record the daemon synthesised (<see cref="Synthesize"/>) stands only while no program has
/// reported one: what the program says about itself beats what BeagleTerm inferred.</item>
/// <item>The terminal's own process exiting on its own forgets the record after <see cref="ExitGrace"/>
/// (<see cref="ForgetAfterGrace"/>) — unless the daemon is going down by then, which is the terminal
/// ending, not the program exiting.</item>
/// </list>
///
/// <para>
/// The token is a secret: it is never logged, never put in an event, never returned by an RPC. It
/// exists only here and in the terminal's initial environment.
/// </para>
/// </summary>
internal sealed class ProgramResumeTracker : IDisposable
{
    internal static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan OwnerPollInterval = TimeSpan.FromSeconds(1);
    internal const int MaxOwners = 256;
    internal const int MaxAncestors = 128;

    private sealed record Record(ProcIdentity Owner, IReadOnlyList<ProcIdentity> Ancestors, ResumeCommand Command)
    {
        public long? GoneSinceMs { get; set; }
    }

    private sealed class Word
    {
        public long Time;
        public long Seq;
        public Record? Record;
    }

    private readonly object _lock = new();
    private readonly string? _token;
    private readonly IResumeProcessInspector _inspector;
    private readonly Action<ResumeCommand?> _persist;
    private readonly Func<bool> _daemonStopping;
    private readonly TimeProvider _time;
    private readonly bool _pollOwners;
    private readonly Osc7577Framer _framer = new();
    private readonly Dictionary<int, Word> _words = new();
    private ProcIdentity? _root;
    private long _seq;
    private ResumeCommand? _persisted;
    private ResumeCommand? _synthesized;
    private ITimer? _poll;
    private ITimer? _exitForget;
    private bool _closed;
    private bool _forgotten;

    /// <param name="persist">Called with the new resume command, or null to forget it, whenever it changes. Never under a caller's lock.</param>
    /// <param name="pollOwners">False in tests, which drive <see cref="CheckOwners"/> themselves.</param>
    /// <param name="daemonStopping">True once the daemon is going down (<see cref="TranscriptStore.DaemonStopping"/>).</param>
    public ProgramResumeTracker(string? token, IResumeProcessInspector inspector, Action<ResumeCommand?> persist,
        TimeProvider? time = null, bool pollOwners = true, Func<bool>? daemonStopping = null)
    {
        _token = token;
        _inspector = inspector;
        _persist = persist;
        _time = time ?? TimeProvider.System;
        _pollOwners = pollOwners;
        _daemonStopping = daemonStopping ?? (static () => false);
    }

    /// <summary>
    /// A tracker that holds only what the daemon synthesises (a <c>/claude</c> pipes chat; a terminal on a
    /// host where reports cannot be verified): no token is issued, so no program can report.
    /// </summary>
    public static ProgramResumeTracker SynthesisOnly(Action<ResumeCommand?> persist, Func<bool>? daemonStopping = null,
        TimeProvider? time = null) =>
        new(null, NoProcesses.Instance, persist, time, pollOwners: false, daemonStopping);

    private sealed class NoProcesses : IResumeProcessInspector
    {
        public static readonly NoProcesses Instance = new();
        public bool Supported => false;
        public uint CurrentUid => uint.MaxValue;
        public ProcInfo? Inspect(int pid) => throw new InvalidOperationException("no reports");
        public string? Cwd(int pid) => null;
    }

    /// <summary>The token to put in the terminal's environment, or null for a synthesis-only tracker. A secret.</summary>
    public string? Token => _token;

    /// <summary>Records the terminal's first process. Reports are only accepted from its descendants.</summary>
    public void SetRoot(int pid)
    {
        if (pid <= 0) return;
        ProcInfo? info;
        try { info = _inspector.Inspect(pid); }
        catch (InvalidOperationException) { return; }
        lock (_lock)
            if (_root is null && info is { } p && p.Uid == _inspector.CurrentUid) _root = p.Identity;
    }

    /// <summary>The command the terminal would be resumed with now, or null.</summary>
    public ResumeCommand? Current
    {
        get { lock (_lock) return Choice()?.Command ?? _synthesized; }
    }

    /// <summary>
    /// The process whose own report is the current record (OSC 7577: verified a descendant of this terminal, of this
    /// uid), or null when the record was synthesised or there is none. What ending "the program that named this
    /// conversation" signals — never a pid read from anywhere else.
    /// </summary>
    public ProcIdentity? CurrentOwner
    {
        get { lock (_lock) return Choice()?.Owner; }
    }

    /// <summary>The current record and the process that reported it, read together; null when no program reported one.</summary>
    public (int Pid, IReadOnlyList<string> Argv)? Reported
    {
        get { lock (_lock) return Choice() is { } r ? (r.Owner.Pid, r.Command.Argv) : null; }
    }

    /// <summary>
    /// Sets (or with null, withdraws) the record BeagleTerm built itself for this terminal or chat. It is
    /// what restart and restore use while no program has reported a record of its own.
    /// </summary>
    public void Synthesize(ResumeCommand? command)
    {
        bool changes;
        ResumeCommand? changed;
        lock (_lock)
        {
            if (_closed) return;
            _synthesized = command is { IsValid: true } ? command with { Synthesized = true } : null;
            (changes, changed) = Recompute();
        }
        if (changes) Persist(changed);
    }

    /// <summary>One chunk of raw PTY output, from the read loop.</summary>
    public void Feed(ReadOnlySpan<byte> chunk)
    {
        if (_token is null) return;
        List<byte[]> bodies;
        lock (_lock)
        {
            if (_closed) return;
            bodies = _framer.Feed(chunk);
        }
        foreach (var body in bodies)
        {
            if (Osc7577.Authenticate(body, _token, _time.GetUtcNow().ToUnixTimeSeconds()) is { } report)
                Apply(report);
        }
    }

    /// <summary>Applies one authenticated report (also the test seam for the record rules).</summary>
    internal void Apply(Osc7577.Report report)
    {
        Record? record = null;
        if (report.Action is Osc7577.Set set) record = FindOwner(report.Pid, set);
        ResumeCommand? changed;
        bool changes;
        lock (_lock)
        {
            if (_closed) return;
            var now = _time.GetUtcNow().ToUnixTimeSeconds();
            // Words without a record only gate time; once the window has passed they gate nothing.
            foreach (var stale in _words.Where(w => w.Value.Record is null && now - w.Value.Time > Osc7577.WindowSeconds)
                         .Select(w => w.Key).ToList())
                _words.Remove(stale);
            _words.TryGetValue(report.Pid, out var previous);
            if (previous is null ? _words.Count >= MaxOwners : report.Time < previous.Time) return;
            var accepted = record is not null || report.Action is Osc7577.Clear;
            _words[report.Pid] = new Word
            {
                // A rejection removes, but only an accepted report advances the time gate.
                Time = accepted ? report.Time : previous?.Time ?? 0,
                Seq = ++_seq,
                Record = record,
            };
            (changes, changed) = Recompute();
            if (_words.Values.Any(w => w.Record is not null)) EnsurePolling();
        }
        if (changes) Persist(changed);
    }

    private Record? FindOwner(int pid, Osc7577.Set set)
    {
        ProcIdentity root;
        lock (_lock)
        {
            if (_root is not { } r) return null;
            root = r;
        }
        try
        {
            if (_inspector.Inspect(pid) is not { } owner || owner.Uid != _inspector.CurrentUid) return null;
            var ancestors = new List<ProcIdentity>();
            var p = owner;
            while (p.Identity != root)
            {
                // The root's pid with another start time is a reused pid, not the root.
                if (p.Identity.Pid == root.Pid || p.Parent <= 0 || ancestors.Count == MaxAncestors) return null;
                if (_inspector.Inspect(p.Parent) is not { } next) return null;
                if (next.Identity.Start > p.Identity.Start || next.Identity.Pid == p.Identity.Pid) return null;
                ancestors.Add(next.Identity);
                p = next;
            }
            // Where to run it: the reported directory, else the owner's own at the moment it reported.
            var cwd = set.Cwd ?? _inspector.Cwd(pid);
            return new Record(owner.Identity, ancestors, new ResumeCommand(set.Argv, cwd));
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>
    /// Drops the record of every owner that has been gone for <see cref="ExitGrace"/>. A pid running
    /// with another start time is gone; a pid the host cannot answer for is left alone.
    /// </summary>
    internal void CheckOwners()
    {
        List<ProcIdentity> owners;
        lock (_lock)
        {
            if (_closed) return;
            owners = _words.Values.Where(w => w.Record is not null).Select(w => w.Record!.Owner).ToList();
        }
        var observed = new List<(ProcIdentity Owner, bool Gone)>();
        foreach (var owner in owners)
        {
            try { observed.Add((owner, _inspector.Inspect(owner.Pid)?.Identity != owner)); }
            catch (InvalidOperationException) { }
        }
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        bool changes = false;
        ResumeCommand? changed = null;
        lock (_lock)
        {
            if (_closed) return;
            foreach (var (owner, gone) in observed)
            {
                if (!_words.TryGetValue(owner.Pid, out var word) || word.Record is not { } record || record.Owner != owner) continue;
                if (!gone) record.GoneSinceMs = null;
                else if (record.GoneSinceMs is null) record.GoneSinceMs = nowMs;
                else if (nowMs - record.GoneSinceMs.Value >= (long)ExitGrace.TotalMilliseconds) word.Record = null;
            }
            (changes, changed) = Recompute();
            if (!_words.Values.Any(w => w.Record is not null)) StopPolling();
        }
        if (changes) Persist(changed);
    }

    /// <summary>The user ended the terminal or chat: the record goes at once, and nothing more is accepted.</summary>
    public void Forget() => ForgetCore();

    private void ForgetCore()
    {
        bool had;
        lock (_lock)
        {
            if (_forgotten) return;
            _forgotten = true;
            _closed = true;
            StopPolling();
            _exitForget?.Dispose();
            _exitForget = null;
            _words.Clear();
            _synthesized = null;
            had = _persisted is not null;
            _persisted = null;
        }
        if (had) Persist(null);
    }

    /// <summary>
    /// The terminal's (or chat's) own process exited while the daemon held it. Per the spec that is the
    /// owner exiting, so the record goes — after <see cref="ExitGrace"/>, and only if the daemon is not
    /// going down by then: a daemon shutting down takes its children with it, and a child that dies a
    /// moment before the daemon notices it is stopping is the terminal ending, which keeps the record.
    /// Nothing more is accepted meanwhile. A later <see cref="Dispose"/> does not cancel it (an exited
    /// process is disposed by retention); only the daemon stopping does.
    /// </summary>
    public void ForgetAfterGrace()
    {
        lock (_lock)
        {
            if (_forgotten || _exitForget is not null) return;
            _closed = true;
            StopPolling();
            _exitForget = _time.CreateTimer(CallbackGuard.ForTimer("resume record exit grace", m => ServerLog.Log(m), () =>
            {
                if (_daemonStopping()) return;
                ForgetCore();
            }, _time), null, ExitGrace, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// The daemon is letting the terminal go without the user ending it (disposal, shutdown): the record
    /// is KEPT — that is what a restart is meant to find — and nothing more is accepted.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _closed = true;
            StopPolling();
        }
    }

    private Record? Choice()
    {
        var records = _words.Values.Where(w => w.Record is not null).ToList();
        return records
            .Where(w => !records.Any(a => !ReferenceEquals(a, w) && w.Record!.Ancestors.Contains(a.Record!.Owner)))
            .MaxBy(w => w.Seq)?.Record;
    }

    private (bool Changes, ResumeCommand? Command) Recompute()
    {
        var command = Choice()?.Command ?? _synthesized;
        if (command is null ? _persisted is null : command.SameAs(_persisted)) return (false, null);
        _persisted = command;
        return (true, command);
    }

    private void Persist(ResumeCommand? command)
    {
        try { _persist(command); }
        catch (Exception ex) { ServerLog.Log($"OSC 7577: resume record not saved: {ex.GetType().Name}"); }
    }

    private void EnsurePolling()
    {
        if (!_pollOwners || _poll is not null) return;
        _poll = _time.CreateTimer(CallbackGuard.ForTimer("resume owner check", m => ServerLog.Log(m), CheckOwners, _time), null, OwnerPollInterval, OwnerPollInterval);
    }

    private void StopPolling()
    {
        _poll?.Dispose();
        _poll = null;
    }
}

/// <summary>
/// Where resume records live across a daemon restart: the daemon's transcript store, kind <see cref="Kind"/>,
/// a header-only file keyed by the id the desktop's attachment row (or process row) carries — the
/// <c>process.*</c> id of a terminal or a <c>/claude</c> chat, the session id of an ACP chat. The
/// store is the daemon's durable per-process record on the host that runs the process (the same place a
/// pipes process's ring and the console timeline go), and those ids are the ones the GUI already sends when
/// restore asks that host which of its recorded work survived (<c>sm.listProcesses</c> / <c>sm.reconcile</c>
/// <c>resumeFor</c>), or attaches a recovered chat (<c>*.attached</c>, <c>process.transcript</c>
/// <c>resume</c>). Restore reads the answer there; nothing else needs to learn a new address.
/// </summary>
internal static class ProgramResumeStore
{
    public const string Kind = "resume";
    internal const int MaxAsked = 256;

    public static void Save(TranscriptStore store, string key, ResumeCommand? command)
    {
        store.ResumeGenerations.AddOrUpdate(key, 1, static (_, g) => g + 1);
        if (command is null || !command.IsValid)
        {
            store.Delete(Kind, key);
            store.ResumeRecorded?.Invoke(key, null);
            return;
        }
        store.ResumeRecorded?.Invoke(key, command);
        store.Begin(Kind, key, new TranscriptHeader
        {
            Command = command.Kind == ResumeKinds.Argv ? command.Argv[0] : command.Command,
            Argv = command.Argv.Count > 0 ? command.Argv : null,
            Cwd = command.Cwd,
            AgentSessionId = command.AgentSessionId,
            ResumeKind = command.Kind == ResumeKinds.Argv ? null : command.Kind,
            Model = command.Model,
            Synthesized = command.Synthesized ? true : null,
            DaemonInstanceId = SessionServer.InstanceId,
        });
    }

    /// <summary>The user ended it: the record goes now.</summary>
    public static void Forget(TranscriptStore store, string key) => Save(store, key, null);

    /// <summary>
    /// The owner exited on its own: the record goes after <see cref="ProgramResumeTracker.ExitGrace"/>,
    /// unless the daemon is stopping by then or the record was written again meanwhile (a restart under the
    /// same id).
    /// </summary>
    public static void ForgetAfterGrace(TranscriptStore store, string key, TimeProvider? time = null)
    {
        store.ResumeGenerations.TryGetValue(key, out var generation);
        ITimer? timer = null;
        timer = (time ?? TimeProvider.System).CreateTimer(_ =>
        {
            timer?.Dispose();
            if (store.DaemonStopping) return;
            store.ResumeGenerations.TryGetValue(key, out var now);
            if (now != generation) return;
            // A timer callback must never throw: it would take the daemon down. A store disposed in
            // the meantime is the daemon going away, which keeps the record anyway.
            try { Save(store, key, null); }
            catch (Exception ex) { ServerLog.Log($"Resume record not forgotten: {ex.GetType().Name}"); }
        }, null, ProgramResumeTracker.ExitGrace, Timeout.InfiniteTimeSpan);
    }

    public static async Task<ResumeCommand?> LoadAsync(TranscriptStore store, string key, CancellationToken ct)
    {
        if (!store.Exists(Kind, key)) return null;
        try
        {
            var header = (await store.LoadAsync(Kind, key, ct).ConfigureAwait(false))?.Header;
            if (header is null) return null;
            var record = new ResumeCommand(header.Argv ?? [], header.Cwd)
            {
                Kind = header.ResumeKind ?? ResumeKinds.Argv,
                AgentSessionId = header.AgentSessionId,
                Command = header.ResumeKind == ResumeKinds.Acp ? header.Command : null,
                Model = header.Model,
                Synthesized = header.Synthesized == true,
            };
            return record.IsValid ? record.ForCurrentLaunch() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"OSC 7577: resume record unreadable: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>The record for one id on the wire, or null (none, or no store).</summary>
    public static async Task<Dictionary<string, object>?> WireForAsync(TranscriptStore? store, string? key, CancellationToken ct) =>
        store is null || string.IsNullOrEmpty(key) || key.Length > 256 ? null
            : (await LoadAsync(store, key, ct).ConfigureAwait(false))?.ToWire();

    /// <summary>
    /// The <c>resumeFor</c> answer: of the asked ids, those with a resume record, as <c>{ id: record }</c>
    /// (<see cref="ResumeCommand.ToWire"/>). Null when not asked or no store. Bounded at <see cref="MaxAsked"/>.
    /// </summary>
    public static async Task<Dictionary<string, object>?> ResumableAsync(TranscriptStore? store,
        System.Text.Json.JsonElement? asked, CancellationToken ct)
    {
        if (store is null || asked is not { ValueKind: System.Text.Json.JsonValueKind.Array } ids) return null;
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        var seen = 0;
        foreach (var el in ids.EnumerateArray())
        {
            if (++seen > MaxAsked) break;
            if (el.ValueKind != System.Text.Json.JsonValueKind.String || el.GetString() is not { Length: > 0 and <= 256 } id
                || result.ContainsKey(id)) continue;
            if (await LoadAsync(store, id, ct).ConfigureAwait(false) is { } command)
                result[id] = command.ToWire();
        }
        return result;
    }
}
