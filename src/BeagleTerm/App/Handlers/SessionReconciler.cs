using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// What a reconcile proved about one recorded id. There are four answers, not two, and the
/// difference is the whole point: only <see cref="Exited"/> may end anything.
///
/// <list type="bullet">
/// <item><see cref="Alive"/> — the daemon lists it running.</item>
/// <item><see cref="Exited"/> — the SAME daemon that owned it says it is gone (with the code when
/// it kept one). The one verdict a caller may turn into <c>exited</c>.</item>
/// <item><see cref="DaemonRestarted"/> — a different daemon is answering, so the id is a casualty
/// of the restart, not an exit. It is reported as an interruption and its record is KEPT
/// (AGENTS.md: "A restart is not an exit", "Never make a failed reattach delete state").</item>
/// <item><see cref="Unverified"/> — the question could not be answered (the RPC failed, the reply
/// was malformed, an older daemon could not say whether it knew the manager, or nothing recorded
/// which daemon owned it). Never deletes and never ends anything.</item>
/// </list>
///
/// Before this the two GUI-side reconciles each had their own two-valued answer: the local one
/// read <c>sm.reconcile</c>'s <c>known: false</c> as "nothing alive" and sent a clean
/// <c>process:exited</c> for every process of a restarted daemon (so the frontend forgot their
/// layout records), and the workspace one marked everything <c>session.list</c> did not name as
/// lost — including ids from another id-space that the list could never have named.
/// </summary>
internal abstract record ReconcileVerdict
{
    private ReconcileVerdict() { }

    public sealed record Alive : ReconcileVerdict;
    public sealed record Exited(int? ExitCode) : ReconcileVerdict;
    public sealed record DaemonRestarted(string? DaemonInstanceId) : ReconcileVerdict;
    public sealed record Unverified(string Reason) : ReconcileVerdict;

    public static readonly ReconcileVerdict IsAlive = new Alive();
}

/// <summary>
/// Which daemon-side registry an id lives in. The daemon has three, and a reconcile that asks one
/// about another's ids gets "not found" for everything — which is exactly how the workspace
/// reconcile came to mark live sessions lost.
/// </summary>
internal enum ReconcileIdSpace
{
    /// <summary><c>session.*</c> — <c>ManagedSession</c>, listed by <c>session.list</c>.</summary>
    PtySession,
    /// <summary><c>process.*</c> under one session manager — answered by <c>sm.reconcile</c>.</summary>
    Process,
    /// <summary>PowerShell session managers — listed by <c>session.list</c> as <c>type: "ps"</c>.</summary>
    SessionManager,
}

/// <summary>
/// The one place a daemon's reconcile answer becomes a <see cref="ReconcileVerdict"/>. Pure: the
/// callers own the RPC and what to send the frontend; this owns what the answer MEANS.
/// </summary>
internal static class SessionReconciler
{
    /// <summary>
    /// True when the daemon answering is provably not the one that was recorded; false when it is
    /// provably the same; null when either side is unknown — which proves nothing, so the caller
    /// must not treat it as either (it is <see cref="ReconcileVerdict.Unverified"/>).
    /// </summary>
    public static bool? DaemonRestartedSince(string? recorded, string? current)
    {
        if (string.IsNullOrEmpty(recorded) || string.IsNullOrEmpty(current)) return null;
        return !string.Equals(recorded, current, StringComparison.Ordinal);
    }

    /// <summary>
    /// What became of the daemon <paramref name="recorded"/> named, now that <paramref name="current"/> answers:
    /// the same process, its successor by live upgrade (<paramref name="lineage"/> says <paramref name="current"/>
    /// holds <paramref name="recorded"/>'s terminals), a different daemon (a restart), or unknown when either side
    /// is. An upgrade is not a restart: the managers it carried keep their ids, and every terminal it carried is
    /// listed by the successor — only what did not move (runspaces, pipes, agents) is gone, and the successor's
    /// own lists say which.
    /// </summary>
    public static DaemonChange ChangeSince(string? recorded, string? current, DaemonLineage? lineage)
    {
        if (string.IsNullOrEmpty(recorded) || string.IsNullOrEmpty(current)) return DaemonChange.Unknown;
        if (string.Equals(recorded, current, StringComparison.Ordinal)) return DaemonChange.Same;
        return lineage?.Descends(current, recorded) == true ? DaemonChange.Upgraded : DaemonChange.Restarted;
    }

    /// <summary>
    /// Verdicts for <paramref name="processIds"/> (<see cref="ReconcileIdSpace.Process"/>) from one
    /// <c>sm.reconcile</c> reply. <paramref name="failure"/> is set when the RPC itself threw.
    /// <paramref name="recordedDaemonInstanceId"/> is the daemon the processes ran under, when the caller knows: a
    /// DIFFERENT one that holds the manager took it over (a live upgrade, a crash recovery), and a process it does not
    /// list was cut off with the old daemon, never an exit (the rule <see cref="ForRecords"/> has).
    /// <paramref name="config"/> is how the manager is connected (<see cref="LeftRunning.Read"/>).
    /// </summary>
    public static IReadOnlyDictionary<string, ReconcileVerdict> FromSmReconcile(
        JsonRpcResponse? response, IReadOnlyCollection<string> processIds, string? failure = null,
        string? recordedDaemonInstanceId = null, TransportConfig? config = null)
    {
        if (failure is not null || response is null)
            return All(processIds, new ReconcileVerdict.Unverified(failure ?? "no reply"));
        if (response.IsError || response.Result is not { ValueKind: JsonValueKind.Object } result)
            return All(processIds, new ReconcileVerdict.Unverified(
                response.Error?.Message ?? "no result"));

        DaemonLineage.Shared.NoteFrom(result);
        var daemonInstanceId = ReadString(result, "daemonInstanceId");
        bool? known = result.TryGetProperty("known", out var knownEl)
            ? knownEl.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

        var left = LeftRunning.Read(result, config);
        // The daemon does not hold this manager at all: it is not the daemon the processes were
        // started on. Every one of them is a casualty of that, never an exit.
        // Except one that was seen to end first (`ended`).
        var ended = ReadEnded(result);
        if (known == false)
            return processIds.Distinct(StringComparer.Ordinal).ToDictionary(id => id,
                id => ended.TryGetValue(id, out var end) ? new ReconcileVerdict.Exited(end)
                    : left.VerdictOf(id) ?? new ReconcileVerdict.DaemonRestarted(daemonInstanceId), StringComparer.Ordinal);

        var alive = ReadIds(result, "alive");
        var lostWithHost = ReadStrings(result, "lostWithHost");
        var exited = ReadExitCodes(result, "exited");
        var takenOver = DaemonRestartedSince(recordedDaemonInstanceId, daemonInstanceId) == true;
        var verdicts = new Dictionary<string, ReconcileVerdict>(StringComparer.Ordinal);
        foreach (var id in processIds)
        {
            if (alive.Contains(id)) verdicts[id] = ReconcileVerdict.IsAlive;
            else if (lostWithHost.Contains(id)) verdicts[id] = new ReconcileVerdict.DaemonRestarted(daemonInstanceId);
            else if (exited.TryGetValue(id, out var code) || ended.TryGetValue(id, out code)) verdicts[id] = new ReconcileVerdict.Exited(code);
            else if (left.VerdictOf(id) is { } running) verdicts[id] = running;
            else if (known == true && takenOver) verdicts[id] = new ReconcileVerdict.DaemonRestarted(daemonInstanceId);
            // The same manager on the same daemon no longer tracks it: it ended and was pruned.
            else if (known == true) verdicts[id] = new ReconcileVerdict.Exited(null);
            // An older daemon answers an unknown manager with three empty arrays and no `known`,
            // which is indistinguishable from a restart. Unproven either way.
            else verdicts[id] = new ReconcileVerdict.Unverified("the daemon did not say whether it knows the manager");
        }
        return verdicts;
    }

    /// <summary>
    /// Verdicts for ids recorded against one host, from its <c>session.list</c> reply
    /// (<see cref="ReconcileIdSpace.PtySession"/> and <see cref="ReconcileIdSpace.SessionManager"/>
    /// both appear there). <paramref name="recordedDaemonInstanceId"/> is the daemon the ids were
    /// last seen under; without it an id the list does not name is unverified, never lost.
    /// </summary>
    public static SessionListReconcile FromSessionList(JsonRpcResponse? response,
        IReadOnlyCollection<string> ids, string? recordedDaemonInstanceId, string? failure = null)
    {
        if (failure is not null || response is null)
            return new(All(ids, new ReconcileVerdict.Unverified(failure ?? "no reply")), null, new());
        if (response.IsError || response.Result is not { } result)
            return new(All(ids, new ReconcileVerdict.Unverified(response.Error?.Message ?? "no result")), null, new());

        JsonElement array = default;
        string? daemonInstanceId = null;
        if (result.ValueKind == JsonValueKind.Array) array = result;
        else if (result.ValueKind == JsonValueKind.Object)
        {
            daemonInstanceId = ReadString(result, "daemonInstanceId");
            DaemonLineage.Shared.NoteFrom(result);
            if (result.TryGetProperty("sessions", out var s) && s.ValueKind == JsonValueKind.Array) array = s;
        }

        var listed = new Dictionary<string, Pty.RemoteSessionInfo>(StringComparer.Ordinal);
        if (array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                var info = Pty.RemoteSessionInfo.FromJson(item);
                if (!string.IsNullOrEmpty(info.Id)) listed[info.Id] = info;
            }
        }

        var states = listed.ToDictionary(kv => kv.Key, kv => new ListedState(kv.Value.Running, kv.Value.ExitCode),
            StringComparer.Ordinal);
        var verdicts = ForRecords(ids.Select(id => new RecordedSession(id, recordedDaemonInstanceId)),
            states, daemonInstanceId);
        return new(verdicts, daemonInstanceId, listed);
    }

    /// <summary>
    /// THE rule for a recorded session, given what one daemon's live list says: listed running is
    /// alive, listed ended is exited (with its code); NOT listed is exited only when the daemon
    /// answering is provably the one that recorded it, a restart casualty when it is provably
    /// another, and unverified when either side is unknown. Every reconcile and every restore
    /// verification goes through here — the frontend used to keep its own copy of the unlisted
    /// half (<c>daemonRestartedSince</c>) and resolved "unknown" the opposite way.
    ///
    /// <para>
    /// A live upgrade's successor (<see cref="DaemonLineage"/>) LISTS every terminal it was handed, so those
    /// are alive by the first rule. One it does not list under a successor stays a restart casualty, never an
    /// exit: what a live upgrade does not move — a <c>/claude</c> pipes process, an agent, a runspace — is cut
    /// off exactly as by a restart, and the daemon's ledger restarts it. Reading the lineage as "the same
    /// daemon" here would answer <c>exited</c> for those and forget their records.
    /// </para>
    /// </summary>
    public static IReadOnlyDictionary<string, ReconcileVerdict> ForRecords(
        IEnumerable<RecordedSession> records, IReadOnlyDictionary<string, ListedState> listed,
        string? currentDaemonInstanceId)
    {
        var verdicts = new Dictionary<string, ReconcileVerdict>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (string.IsNullOrEmpty(record.Id) || verdicts.ContainsKey(record.Id)) continue;
            if (listed.TryGetValue(record.Id, out var state))
            {
                verdicts[record.Id] = state.Running ? ReconcileVerdict.IsAlive : new ReconcileVerdict.Exited(state.ExitCode);
                continue;
            }
            verdicts[record.Id] = DaemonRestartedSince(record.DaemonInstanceId, currentDaemonInstanceId) switch
            {
                true => new ReconcileVerdict.DaemonRestarted(currentDaemonInstanceId),
                // Same daemon, and it does not list the id: it ended while we were away.
                false => new ReconcileVerdict.Exited(null),
                null => new ReconcileVerdict.Unverified(
                    string.IsNullOrEmpty(record.DaemonInstanceId)
                        ? "no record of which daemon owned it"
                        : "the host did not say which daemon answered"),
            };
        }
        return verdicts;
    }

    /// <summary>
    /// Restore's verification of <paramref name="records"/> against an <c>sm.listProcesses</c>
    /// result (<c>{ processes: [{ id, state, exitCode? }], daemonInstanceId? }</c>). A process in
    /// state <c>exited</c> or <c>stopped</c> is listed ended. <paramref name="fallbackDaemonInstanceId"/>
    /// answers for a list that does not name its daemon (an older host). <paramref name="config"/> is how the manager is
    /// connected (<see cref="LeftRunning.Read"/>).
    /// </summary>
    public static IReadOnlyDictionary<string, ReconcileVerdict> FromProcessList(
        JsonElement result, IReadOnlyCollection<RecordedSession> records, string? fallbackDaemonInstanceId, TransportConfig? config = null)
    {
        var listed = new Dictionary<string, ListedState>(StringComparer.Ordinal);
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("processes", out var processes) && processes.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in processes.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object || ReadString(p, "id") is not { } id) continue;
                var state = ReadString(p, "state");
                listed[id] = new ListedState(state is not ("exited" or "stopped"), ReadInt(p, "exitCode"));
            }
        }
        var daemon = ListDaemon(result) ?? fallbackDaemonInstanceId;
        var verdicts = ForRecords(records, listed, daemon);
        // Gone with the process that ran them, on the same daemon: a loss to report, as a restart's casualties are.
        var lost = ReadStrings(result, "lostWithHost");
        // Seen to end, by this daemon or the one it took over from: proof, where "not listed" is none.
        var ended = ReadEnded(result);
        var left = LeftRunning.Read(result, config);
        return verdicts.ToDictionary(v => v.Key,
            v => v.Value is ReconcileVerdict.Alive ? v.Value
                : ended.TryGetValue(v.Key, out var code) ? new ReconcileVerdict.Exited(code)
                : lost.Contains(v.Key) ? new ReconcileVerdict.DaemonRestarted(daemon)
                : listed.ContainsKey(v.Key) ? v.Value : left.VerdictOf(v.Key) ?? v.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// Restore's verification of recorded agent chats against an agent journal's list
    /// (<c>acp.list</c>: <c>{ sessions: [{ sessionId, exited? }], daemonInstanceId? }</c>).
    /// </summary>
    public static IReadOnlyDictionary<string, ReconcileVerdict> FromAgentList(
        JsonElement result, IReadOnlyCollection<RecordedSession> records, string? fallbackDaemonInstanceId = null)
    {
        var listed = new Dictionary<string, ListedState>(StringComparer.Ordinal);
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("sessions", out var sessions) && sessions.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in sessions.EnumerateArray())
            {
                if (s.ValueKind != JsonValueKind.Object || ReadString(s, "sessionId") is not { } id) continue;
                var exited = s.TryGetProperty("exited", out var ex) && ex.ValueKind == JsonValueKind.True;
                listed[id] = new ListedState(!exited, null);
            }
        }
        return ForRecords(records, listed, ListDaemon(result) ?? fallbackDaemonInstanceId);
    }

    /// <summary>
    /// The records a restore asks about, from a request's <c>verify</c> array
    /// (<c>[{ id, daemonInstanceId? }]</c>). Empty when the request carried none.
    /// </summary>
    public static IReadOnlyList<RecordedSession> ReadRecords(JsonElement payload, string name = "verify")
    {
        var records = new List<RecordedSession>();
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return records;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && ReadString(item, "id") is { } id)
                records.Add(new RecordedSession(id, ReadString(item, "daemonInstanceId")));
        }
        return records;
    }

    /// <summary>
    /// The wire form the frontend switches on: <c>{ verdict: "alive" | "exited" |
    /// "daemon-restarted" | "unverified", exitCode?, daemonInstanceId?, reason? }</c>.
    /// </summary>
    public static Dictionary<string, object?> ToWire(ReconcileVerdict verdict)
    {
        var wire = new Dictionary<string, object?>(StringComparer.Ordinal);
        switch (verdict)
        {
            case ReconcileVerdict.Alive:
                wire["verdict"] = "alive";
                break;
            case ReconcileVerdict.Exited e:
                wire["verdict"] = "exited";
                if (e.ExitCode is { } code) wire["exitCode"] = code;
                break;
            case ReconcileVerdict.DaemonRestarted r:
                wire["verdict"] = "daemon-restarted";
                if (r.DaemonInstanceId is { } daemon) wire["daemonInstanceId"] = daemon;
                break;
            case ReconcileVerdict.Unverified u:
                wire["verdict"] = "unverified";
                wire["reason"] = u.Reason;
                break;
        }
        return wire;
    }

    /// <summary>Every verdict in its wire form, keyed by id.</summary>
    public static Dictionary<string, object?> ToWire(IReadOnlyDictionary<string, ReconcileVerdict> verdicts)
        => verdicts.ToDictionary(kv => kv.Key, kv => (object?)ToWire(kv.Value), StringComparer.Ordinal);

    private static string? ListDaemon(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return null;
        DaemonLineage.Shared.NoteFrom(result);
        return ReadString(result, "daemonInstanceId");
    }

    private static int? ReadInt(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v)
            ? v : null;

    private static Dictionary<string, ReconcileVerdict> All(IEnumerable<string> ids, ReconcileVerdict v)
        => ids.Distinct(StringComparer.Ordinal).ToDictionary(id => id, _ => v, StringComparer.Ordinal);

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            && el.GetString() is { Length: > 0 } s ? s : null;

    private static HashSet<string> ReadStrings(JsonElement result, string name)
        => result.ValueKind == JsonValueKind.Object && result.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];

    private static HashSet<string> ReadIds(JsonElement result, string name)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (result.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var item in arr.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && ReadString(item, "id") is { } id) ids.Add(id);
        return ids;
    }

    /// <summary><c>ended</c> on a list or a reconcile, <c>{ id: { exitCode? } }</c>: processes the host saw end by themselves.</summary>
    private static Dictionary<string, int?> ReadEnded(JsonElement result)
        => result.ValueKind == JsonValueKind.Object && result.TryGetProperty("ended", out var ended) && ended.ValueKind == JsonValueKind.Object
            ? ended.EnumerateObject().ToDictionary(e => e.Name, e => ReadInt(e.Value, "exitCode"), StringComparer.Ordinal)
            : [];

    private static Dictionary<string, int?> ReadExitCodes(JsonElement result, string name)
    {
        var codes = new Dictionary<string, int?>(StringComparer.Ordinal);
        if (result.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || ReadString(item, "id") is not { } id) continue;
                codes[id] = item.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number
                    ? ec.GetInt32() : null;
            }
        }
        return codes;
    }
}

/// <summary>
/// <c>stillRunning</c> on a daemon's reply: terminals a crashed daemon left that run in their host and that this one has
/// not reconnected to yet. Never a loss. The daemon goes on trying, so the same question gets another answer later.
/// </summary>
/// <param name="Ids">All it can name.</param>
/// <param name="Unnamed">One it cannot name may be of the manager asked about.</param>
/// <param name="Any">One of them, named or not, may be: whose it was cannot be told, so that manager is not proven gone.</param>
internal readonly record struct LeftRunning(IReadOnlySet<string>? Ids, bool Unnamed, bool Any)
{
    internal const string Reason = "Still running. BeagleTerm hasn't reconnected to it yet, and keeps trying.";
    internal const string MayRunReason = "BeagleTerm is still reconnecting to terminals";

    /// <summary>
    /// What the reply says for a manager connected by <paramref name="config"/>. Terminals on another computer have a program
    /// of their own that holds them, and one that is silent says nothing about this computer's: only a PowerShell session on
    /// another computer waits for it, and a manager whose connection is not known (null).
    /// </summary>
    public static LeftRunning Read(JsonElement result, TransportConfig? config)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("stillRunning", out var el) || el.ValueKind != JsonValueKind.Object)
            return default;
        HashSet<string> Names(string name) => el.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToHashSet(StringComparer.Ordinal) : [];
        bool Says(string name) => el.TryGetProperty(name, out var u) && u.ValueKind == JsonValueKind.True;
        var (ids, mayBeRemote) = (Names("ids"), config is null or PsRemoteTransportConfig);
        var unnamed = Says("unnamed") || (mayBeRemote && Says("unnamedRemote"));
        return new(ids, unnamed, unnamed || (mayBeRemote ? ids : ids.Except(Names("remoteIds"))).Any());
    }

    public ReconcileVerdict? VerdictOf(string id) => Ids?.Contains(id) == true ? new ReconcileVerdict.Unverified(Reason)
        : Unnamed ? new ReconcileVerdict.Unverified(MayRunReason) : null;
}

/// <summary>A session restore or a reconcile asks about: its id and the daemon it was recorded under.</summary>
internal readonly record struct RecordedSession(string Id, string? DaemonInstanceId);

/// <summary>What a daemon's live list says about one id it names.</summary>
internal readonly record struct ListedState(bool Running, int? ExitCode);

/// <summary>A <c>session.list</c> reconcile: the verdicts, the daemon that answered, and what it listed.</summary>
internal sealed record SessionListReconcile(
    IReadOnlyDictionary<string, ReconcileVerdict> Verdicts,
    string? DaemonInstanceId,
    Dictionary<string, Pty.RemoteSessionInfo> Listed);

/// <summary>
/// Which daemon instance last answered for each connection key. A reconcile needs the daemon its
/// ids were recorded under to tell a restart from an exit, and no transport but the local one
/// keeps it. Fed by every answer that carries an instance id (sm:connect, each reconcile).
/// </summary>
internal sealed class DaemonInstanceLedger
{
    private readonly ConcurrentDictionary<string, string> _byConnectionKey = new(StringComparer.Ordinal);

    /// <summary>
    /// The replace flows told which daemon answers for a host (<see cref="ReplaceFlows.DaemonSeen"/>): every place that learns
    /// it notes it here, so a flow whose daemon was replaced — by the flow or by anything else — ends on the same fact.
    /// </summary>
    public ReplaceFlows Flows { get; init; } = ReplaceFlows.Default;

    public void Note(string? connectionKey, string? daemonInstanceId)
    {
        if (string.IsNullOrEmpty(connectionKey) || string.IsNullOrEmpty(daemonInstanceId)) return;
        _byConnectionKey[connectionKey] = daemonInstanceId;
        Flows.DaemonSeen(connectionKey, daemonInstanceId);
    }

    public string? For(string? connectionKey)
        => connectionKey is not null && _byConnectionKey.TryGetValue(connectionKey, out var id) ? id : null;
}

/// <summary>What became of a recorded daemon (<see cref="SessionReconciler.ChangeSince"/>).</summary>
internal enum DaemonChange
{
    /// <summary>Either side is unknown: proves nothing.</summary>
    Unknown,
    /// <summary>The same daemon process answers.</summary>
    Same,
    /// <summary>A different daemon answers that holds the recorded one's terminals by live upgrade.</summary>
    Upgraded,
    /// <summary>A different daemon answers that is not its successor: everything the recorded one held is gone.</summary>
    Restarted,
}

/// <summary>
/// Which daemon instances took over which by live upgrade, as the daemons themselves report it
/// (<c>predecessorInstanceIds</c> on <c>health</c>, <c>sm.connect</c> and the reconcile lists; newest first,
/// bounded daemon-side). A new <c>InstanceId</c> used to be read, everywhere in the GUI, as "the daemon that
/// owned these is gone": after an upgrade every pane was tombstoned "lost · daemon restarted" and a
/// "Session daemon restarted" toast went up while every terminal was still running in the successor.
///
/// <para>
/// One table for the process: instance ids are GUIDs, so the hosts never collide, and a successor is a fact
/// about the daemon, not about whichever handler happened to read it. Bounded: the oldest daemons are
/// forgotten first, and a forgotten predecessor reads as a restart — the safe side.
/// </para>
/// </summary>
internal sealed class DaemonLineage
{
    /// <summary>The process's table, fed by every reply that carries a lineage.</summary>
    public static DaemonLineage Shared { get; } = new();

    internal const int MaxDaemons = 256;

    private readonly object _gate = new();
    private readonly Dictionary<string, string[]> _predecessors = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    /// <summary>Records that <paramref name="instanceId"/> holds the terminals of <paramref name="predecessors"/> (newest first).</summary>
    public void Note(string? instanceId, IEnumerable<string>? predecessors)
    {
        if (string.IsNullOrEmpty(instanceId) || predecessors is null) return;
        var ids = predecessors.Where(p => !string.IsNullOrEmpty(p) && p != instanceId).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return;
        lock (_gate)
        {
            if (!_predecessors.ContainsKey(instanceId))
            {
                _order.Enqueue(instanceId);
                while (_order.Count > MaxDaemons) _predecessors.Remove(_order.Dequeue());
            }
            _predecessors[instanceId] = ids;
        }
    }

    /// <summary>
    /// Notes the lineage a daemon's reply carries: <c>predecessorInstanceIds</c> (else an older successor's single
    /// <c>predecessorInstanceId</c>) against its <c>instanceId</c> / <c>daemonInstanceId</c>.
    /// </summary>
    public void NoteFrom(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return;
        var self = Str(result, "instanceId") ?? Str(result, "daemonInstanceId");
        if (self is null) return;
        var ids = new List<string>();
        if (result.TryGetProperty("predecessorInstanceIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id) ids.Add(id);
        }
        else if (Str(result, "predecessorInstanceId") is { } one) ids.Add(one);
        Note(self, ids);
    }

    /// <summary>
    /// True when <paramref name="current"/> took over <paramref name="earlier"/>'s terminals by live upgrade,
    /// directly or through a chain (A → B → C), as far as this table knows. False for the same id.
    /// </summary>
    public bool Descends(string? current, string? earlier)
    {
        if (string.IsNullOrEmpty(current) || string.IsNullOrEmpty(earlier) || current == earlier) return false;
        lock (_gate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { current };
            var frontier = new Queue<string>();
            frontier.Enqueue(current);
            while (frontier.Count > 0)
            {
                if (!_predecessors.TryGetValue(frontier.Dequeue(), out var ids)) continue;
                foreach (var id in ids)
                {
                    if (id == earlier) return true;
                    if (seen.Add(id)) frontier.Enqueue(id);
                }
            }
            return false;
        }
    }

    private static string? Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            && el.GetString() is { Length: > 0 } s ? s : null;
}
