using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What a stop request names: <c>processIds</c> (daemon process ids, and — for the shell — the
/// manager's session key or its id), or <c>allProcesses: true</c>. Parsed once, bounded, and asked
/// by everything a stop decides: which processes end, whether the shell ends, which transcripts go.
/// </summary>
internal sealed class StopRequest
{
    /// <summary>Most ids a stop may name; the rest are ignored, which keeps them (the safe side).</summary>
    internal const int MaxNamed = 1024;

    private StopRequest(bool all, IReadOnlySet<string> named) { All = all; Named = named; }

    /// <summary>The caller owns everything in the manager (a per-tile session, a backend reset).</summary>
    public bool All { get; }

    public IReadOnlySet<string> Named { get; }

    public static StopRequest From(JsonRpcRequest request)
    {
        var all = request.GetParam("allProcesses") is { ValueKind: JsonValueKind.True };
        var named = new List<string>();
        if (request.GetParam("processIds") is { ValueKind: JsonValueKind.Array } ids)
            foreach (var id in ids.EnumerateArray())
                if (id.ValueKind == JsonValueKind.String && id.GetString() is { } s) named.Add(s);
        return Naming(named, all);
    }

    /// <summary>A stop naming <paramref name="ids"/> — the in-daemon callers' form of <see cref="From"/>, bounded alike.</summary>
    public static StopRequest Naming(IEnumerable<string> ids, bool all = false)
    {
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in ids)
        {
            if (named.Count >= MaxNamed) break;
            if (s is { Length: > 0 and <= 512 }) named.Add(s);
        }
        return new StopRequest(all, named);
    }

    public bool NamesProcess(string processId) => All || Named.Contains(processId);

    /// <summary>
    /// Whether the caller names the manager's own shell — its runspace, console history, running
    /// and queued commands, jobs — by the session key it was connected under (a PowerShell tab's
    /// layout process id, or a PTY tile's own id) or by the manager id.
    /// </summary>
    public bool NamesShell(string? sessionKey, string? managerId)
        => All || (sessionKey is not null && Named.Contains(sessionKey))
               || (managerId is not null && Named.Contains(managerId));

    public bool NamesShell(SessionManagerInstance sm)
        => NamesShell(SessionManagerRegistry.SessionKeyOf(sm.IndexKey), sm.Id);
}

/// <summary>
/// Every process a stop names counts as closed from before the first one is stopped until the stop is over. They are
/// stopped one after another, and one that was started to end with its parent ends as soon as that parent does: without
/// the mark it would pass for a program that ended by itself, and leave a last screen nobody comes back for.
/// </summary>
internal sealed class ClosingMarks : IDisposable
{
    private readonly List<ManagedProcess> _marked;

    /// <param name="managers">The managers this stop ends processes in, and no others.</param>
    /// <param name="named">Every process it is going to end.</param>
    public ClosingMarks(IEnumerable<SessionManagerInstance> managers, IReadOnlySet<string> named)
    {
        _marked = named.Count == 0 ? [] : [.. managers.SelectMany(sm => sm.GetAllProcesses()).Where(p => named.Contains(p.Id))];
        foreach (var process in _marked) process.MarkClosing();
    }

    public void Dispose()
    {
        foreach (var process in _marked) process.UnmarkClosing();
        _marked.Clear();
    }
}

/// <summary>What <see cref="SessionManagerStopRule.ApplyAsync"/> decided.</summary>
/// <param name="Whole">Nothing the caller did not name is live: stop and forget the manager.</param>
/// <param name="KeptProcessIds">Live processes the caller did not name, which were kept.</param>
/// <param name="ShellKept">The manager's own shell was not named and is somebody's: kept, unmarked.</param>
/// <param name="Starting">A process was still starting in it: it has no id yet, so nobody can say whose it is.</param>
internal sealed record StopOutcome(bool Whole, IReadOnlyList<string> KeptProcessIds, bool ShellKept, bool Starting = false);

/// <summary>What one <c>sm.stop</c> addresses: exactly one of key, manager id or process id.</summary>
internal sealed record SmStopSelector(string? SessionKey, string? SessionManagerId, string? ProcessId, bool LegacyOnly = false)
{
    public static SmStopSelector Key(string key) => new(key, null, null);
    public static SmStopSelector Manager(string id, bool legacyOnly = false) => new(null, id, null, legacyOnly);
    public static SmStopSelector Process(string id) => new(null, null, id);
}

/// <summary>
/// What <see cref="SmRpcHandler.StopAsync"/> did. <see cref="RefusedHolder"/> and
/// <see cref="Invalid"/> mean nothing was stopped; otherwise the stop succeeded, and
/// <see cref="Retained"/> says the manager was kept for what the caller did not name.
/// </summary>
internal sealed record SmStopResult(
    bool Found,
    bool Retained = false,
    IReadOnlyList<string>? KeptProcessIds = null,
    bool ShellKept = false,
    bool KeylessSessionsPresent = false,
    string? RefusedHolder = null,
    string? Invalid = null)
{
    /// <summary>A process was still starting in the manager that was kept (<see cref="StopOutcome.Starting"/>).</summary>
    public bool Starting { get; init; }
    public IReadOnlyList<string> KeptProcessIds { get; init; } = KeptProcessIds ?? [];
    public static SmStopResult Refused(string holder) => new(Found: true, RefusedHolder: holder);
}

/// <summary>
/// The one rule for ending a session manager: <b>a stop ends what its caller names, never what it
/// does not.</b> Every caller that stops a manager — <c>sm.stop</c> by key or id,
/// <c>sm.disconnect</c> — asks this, and no client re-decides it.
///
/// <para>
/// A manager is not one terminal. A tmux pane runs in the session of the pane that split it, a
/// terminal docked from an inline block runs in its PowerShell tab's session, and a terminal moved
/// to another desktop keeps the session it was born in. So the processes in one manager can be
/// shown on several desktops, in several windows, and only the daemon sees all of them. Disposing
/// a manager kills everything in it: shutting down a desktop of tmux panes took every other
/// terminal in the leader's session with it.
/// </para>
///
/// <para>
/// The manager's own shell is one more unit, named like the rest: by its session key or id in
/// <c>processIds</c>. A keyed shell is somebody's tab, and an unkeyed one running a command or a
/// job has work in it; either is kept unless named. Live processes not named are kept, and so are
/// spawns still in flight (a split racing a shutdown). When the shell is kept the manager simply
/// stays — it is a live tab. When the shell was named but other processes are kept, the manager is
/// marked <see cref="SessionManagerInstance.ReleaseWhenIdle"/> so the sweep ends it once they are
/// gone; a later claim (reattach, adoption) clears the mark. Transcripts go only for what was
/// named. A caller that names nothing ends nothing it cannot see.
/// </para>
/// </summary>
internal static class SessionManagerStopRule
{
    /// <summary>
    /// The window that holds a live terminal this stop names, when <paramref name="caller"/> may not end that unasked
    /// (<see cref="OwnershipGuard.IsUserHeld"/>); else null. Asked whoever holds the manager: a program can hold a manager, or find
    /// it detached, while the user has one of its terminals on screen. A window ends what it names in a manager it holds.
    /// </summary>
    public static string? UserHolding(SessionManagerInstance sm, StopRequest stop, ServerClient caller) =>
        sm.GetAllProcesses()
            .Where(p => p.Model.State != ProcessModelState.Exited && stop.NamesProcess(p.Id))
            .Select(p => p.LiveGuardedBy)
            .FirstOrDefault(holder => OwnershipGuard.IsUserHeld(holder, caller));

    /// <summary>
    /// Applies the rule to <paramref name="sm"/>. When the outcome is <see cref="StopOutcome.Whole"/>
    /// the manager's admission is already closed and the caller stops it whole; otherwise the named
    /// processes have been stopped (and their transcripts deleted) here.
    /// </summary>
    public static async Task<StopOutcome> ApplyAsync(SessionManagerInstance sm, StopRequest stop, CancellationToken ct)
    {
        if (stop.All) return new StopOutcome(true, [], false);

        var shellNamed = stop.NamesShell(sm);
        var shellKept = !shellNamed && (sm.UserOwned || sm.HasLiveShellWork);
        bool Unnamed(ManagedProcess p) => !stop.Named.Contains(p.Model.Id);

#if STATEWALK_SEAMS
        StatewalkSeams.At("session.stop.read");
#endif
        // Close admission atomically with the "nothing unnamed is live or in flight" check, so a spawn
        // cannot slip in between the verdict and the stop and be killed as part of a manager it was not
        // in. What is live is read there and not before: a pane that finished starting after such a read
        // was neither live in it nor in flight any more, and was ended with the manager.
        if (!shellKept && sm.TryCloseAdmissionUnlessSpawning(keeps: Unnamed))
            return new StopOutcome(true, [], false);

        // In flight first: a process is live before it is no longer in flight, so it is in one of the two.
        var starting = sm.SpawnsInFlight;
        var processes = sm.GetAllProcesses().ToList();
        var kept = processes.Where(p => p.Model.State != ProcessModelState.Exited && Unnamed(p)).Select(p => p.Model.Id).ToList();

        // Mark before stopping: a sweep landing between the stops and the mark must not find an
        // unmarked manager and keep it forever, nor a marked one with the named still running.
        // Never when the shell is kept: that manager is a live tab, not one awaiting its end.
        if (!shellKept) sm.ReleaseWhenIdle = true;
        foreach (var process in processes.Where(p => stop.Named.Contains(p.Model.Id)))
        {
            if (process.Model.State != ProcessModelState.Exited) await process.StopAsync(ct);
            await process.DeleteTranscriptAsync(ct);
        }
        ServerLog.Log($"sm stop: kept session manager {sm.Id[..Math.Min(8, sm.Id.Length)]}" +
            (shellKept ? " (its shell was not named)" : "; released once the rest exit") +
            $": {kept.Count} process(es) and {starting} spawn(s) the caller did not name");
        return new StopOutcome(false, kept, shellKept, starting > 0);
    }
}
