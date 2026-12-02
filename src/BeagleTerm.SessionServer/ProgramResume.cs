using System.Globalization;

namespace BeagleTerm.SessionServer;

/// <summary>The command a terminal's program asked to be resumed with (OSC 7577): argv, and where to run it.</summary>
internal sealed record ResumeCommand(IReadOnlyList<string> Argv, string? Cwd)
{
    public bool SameAs(ResumeCommand? other) =>
        other is not null && Cwd == other.Cwd && Argv.SequenceEqual(other.Argv, StringComparer.Ordinal);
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
            Supported = uid != 0 && Directory.Exists("/proc/self");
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
    private readonly string _token;
    private readonly IResumeProcessInspector _inspector;
    private readonly Action<ResumeCommand?> _persist;
    private readonly TimeProvider _time;
    private readonly bool _pollOwners;
    private readonly Osc7577Framer _framer = new();
    private readonly Dictionary<int, Word> _words = new();
    private ProcIdentity? _root;
    private long _seq;
    private ResumeCommand? _persisted;
    private ITimer? _poll;
    private bool _closed;

    /// <param name="persist">Called with the new resume command, or null to forget it, whenever it changes. Never under a caller's lock.</param>
    /// <param name="pollOwners">False in tests, which drive <see cref="CheckOwners"/> themselves.</param>
    public ProgramResumeTracker(string token, IResumeProcessInspector inspector, Action<ResumeCommand?> persist,
        TimeProvider? time = null, bool pollOwners = true)
    {
        _token = token;
        _inspector = inspector;
        _persist = persist;
        _time = time ?? TimeProvider.System;
        _pollOwners = pollOwners;
    }

    /// <summary>The token to put in the terminal's environment. A secret.</summary>
    public string Token => _token;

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
        get { lock (_lock) return Choice()?.Command; }
    }

    /// <summary>One chunk of raw PTY output, from the read loop.</summary>
    public void Feed(ReadOnlySpan<byte> chunk)
    {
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

    /// <summary>The user ended the terminal (or it ended on its own): the record goes, and nothing more is accepted.</summary>
    public void Forget()
    {
        bool had;
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            StopPolling();
            _words.Clear();
            had = _persisted is not null;
            _persisted = null;
        }
        if (had) _persist(null);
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
        var command = Choice()?.Command;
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
        _poll = _time.CreateTimer(_ => CheckOwners(), null, OwnerPollInterval, OwnerPollInterval);
    }

    private void StopPolling()
    {
        _poll?.Dispose();
        _poll = null;
    }
}

/// <summary>
/// Where a terminal's resume command lives across a daemon restart: the daemon's transcript store, kind
/// <see cref="Kind"/>, keyed by the <c>process.*</c> id — a header-only file. The store is the daemon's
/// durable per-process record on the host that runs the process (the same place a pipes process's ring
/// and the console timeline go), and the id is the one the GUI already sends when restore asks that host
/// which of its recorded processes survived (<c>sm.listProcesses</c> / <c>sm.reconcile</c>
/// <c>resumeFor</c>). Restore reads the answer there; nothing else needs to learn a new address.
/// </summary>
internal static class ProgramResumeStore
{
    public const string Kind = "resume";
    internal const int MaxAsked = 256;

    public static void Save(TranscriptStore store, string processId, ResumeCommand? command)
    {
        if (command is null)
        {
            store.Delete(Kind, processId);
            return;
        }
        store.Begin(Kind, processId, new TranscriptHeader
        {
            Command = command.Argv[0],
            Argv = command.Argv,
            Cwd = command.Cwd,
            DaemonInstanceId = SessionServer.InstanceId,
        });
    }

    public static async Task<ResumeCommand?> LoadAsync(TranscriptStore store, string processId, CancellationToken ct)
    {
        if (!store.Exists(Kind, processId)) return null;
        try
        {
            var header = (await store.LoadAsync(Kind, processId, ct).ConfigureAwait(false))?.Header;
            return header?.Argv is { Count: > 0 and <= Osc7577.MaxArgs } argv ? new ResumeCommand(argv, header.Cwd) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"OSC 7577: resume record unreadable: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// The <c>resumeFor</c> answer: of the asked process ids, those with a recorded resume command, as
    /// <c>{ id: { argv, cwd } }</c>. Null when not asked or no store. Bounded at <see cref="MaxAsked"/>.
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
                result[id] = command.Cwd is null ? new { argv = command.Argv } : new { argv = command.Argv, cwd = command.Cwd };
        }
        return result;
    }
}
