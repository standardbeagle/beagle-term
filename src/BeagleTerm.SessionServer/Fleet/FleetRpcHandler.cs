using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// <c>fleet.*</c> — agents take turns on shared machines (docs/features/fleet-leases.md).
///
/// <para>
/// <b>One owner</b> (<see cref="FleetHome"/>): the daemon on the inventory's hub when
/// <c>machines.kdl</c> names one, else the daemon of the computer running the BeagleTerm window (the
/// <c>--local</c> daemon). Leases must be one table that every host's agents see, and daemons never
/// talk to each other (<see cref="DesktopForwarding"/>): the window is the only thing that reaches
/// every host. So this handler runs in one of two modes. On the owner it decides — with or without a
/// window, so the agents on the hub keep their leases while the user's computer sleeps. Elsewhere it
/// proves the caller from its token, hands the request to ONE window as <c>fleet.forwardRequested</c>
/// (<see cref="WindowRequests"/>, the mechanism <c>desktop.forward</c> and <c>window.call</c> share),
/// and the window performs it on the owner (<c>fleet.home</c> says which daemon that is) on that
/// caller's behalf.
/// </para>
///
/// <para>
/// <b>A holder is a process its daemon proved, never a name.</b> Locally: the process the request's
/// <c>callerToken</c> maps to (<see cref="CallerIdentity"/>). Relayed: <c>onBehalfOf {host, processId}</c>,
/// believed only from a window — the host is the one whose bridge the window received the request on,
/// so a remote daemon cannot even name its own host. A lease ends on its holder's release, when its
/// holder's process goes (locally <see cref="OnProcessGone"/>; remotely the holder's daemon forwards a
/// release-all when the process it forwarded for goes), when nobody renews it within its TTL, or when
/// the user releases it from the window (<c>force: "user"</c>, after the window's confirm). Another
/// agent cannot release it.
/// </para>
///
/// <para>
/// <b>Errors are fixed text</b> keyed by <c>data.reason</c> (<see cref="Reasons"/>); a relayed answer
/// is reduced to a reason from this set, never the window's or the owner's own words.
/// </para>
/// </summary>
internal sealed partial class FleetRpcHandler : RpcHandlerBase, IHandoverParticipant, IDisposable
{
    internal const int MaxPendingForwards = 64;
    internal const int MaxIdChars = 128;
    internal const int MaxHostChars = 256;
    internal const int MaxResultBytes = 256 * 1024;
    internal static readonly TimeSpan ForwardTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(25);
    internal static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(15);
    /// <summary>How long a waiting lease outlives the connection that waited on it (a redial renews it from a new one).</summary>
    internal static readonly TimeSpan WaiterGoneGrace = TimeSpan.FromSeconds(20);

    internal static readonly IReadOnlyDictionary<string, string> Reasons = new Dictionary<string, string>
    {
        ["bad-request"] = "That request is not well formed",
        ["no-incident"] = "No such over-use incident: use the id from BeagleTerm's message",
        ["no-identity"] = "This client is not a BeagleTerm terminal: run it inside the terminal that will hold the lease",
        ["unknown"] = "No fleet resource has that name or kind (bctl fleet resources list)",
        ["busy"] = "Too many leases are held or waiting",
        ["not-found"] = "No such lease: it was released, it expired, or the daemon that held the table restarted",
        ["not-yours"] = "Refused: that belongs to another terminal; only it, or the user from the window, may do this",
        ["in-use"] = "That resource is leased or waited for; release it first",
        ["invalid"] = "That resource is not valid",
        ["not-saved"] = "The resource list could not be saved",
        ["no-window"] = "This host's daemon reaches the fleet's lease table through the BeagleTerm window, and no window is attached to it",
        ["timeout"] = "The BeagleTerm window did not answer in time",
        ["window-gone"] = "The BeagleTerm window closed before answering",
        ["unreachable"] = "The computer running the BeagleTerm window could not be reached",
        ["failed"] = "The fleet request failed",
        ["force-required"] = "That is not yours: cancelling it from the window needs the user's confirmation (force: \"user\")",
        ["no-tman"] = "tman is not installed on that machine, so nothing can be booked there",
        ["not-here"] = "This daemon does not aggregate the fleet; the daemon beside the BeagleTerm window does",
        ["refused"] = "tman refused the reservation",
        ["cancelled"] = "The reservation was cancelled before its turn came",
        ["displaced"] = "Another session server on this host keeps the fleet's leases now, and this terminal's server gives out none: ask from a new terminal",
        ["not-waiting"] = "That run is not waiting any more: it started, or it ended",
        ["grant-needed"] = "That machine starts a run past a protected waiter only for the user's own window, and wants its signature",
        ["would-delay"] = "Not started now: it would delay a run that has waited longer or was promised its start. It keeps its place in line",
        ["not-your-project"] = "Refused: your terminal does not belong to that project; you may lower only your own, and the user any (Fleet panel)",
        ["not-lower"] = "Refused: that would raise the run, the project, or one of its waiting runs above the priority it has now; only the user may raise one (Fleet panel)",
        ["start-is-the-users"] = "Refused: only the user may start a waiting run now (Fleet panel); it keeps its place in line",
        ["priority-unknown"] = "Cannot check the current priority of that run or project, so nothing was changed",
        ["ambiguous"] = "This terminal holds more than one lease, and other agents in it may be using them: name the one to release (bctl fleet release <id>), or release them all (--all)",
    };

    /// <summary>The fields a forwarded request may carry; anything else (a token, an onBehalfOf, force) stays here.</summary>
    private static readonly string[] ForwardFields = ["target", "reason", "ttlMs", "waitMs", "leaseId", "all", "only", "name", "kind", "capacity",
        "machine", "allocationId", "queue", "cores", "memMb", "slots", "wait", "agentSession", "agentLabel", "parent", "days",
        "incident", "action", "note", "priority", "repo", "active"];

    /// <summary>The longest a reservation waits inside one request (heartbeats keep the request alive meanwhile).</summary>
    internal static readonly TimeSpan MaxReserveWait = TimeSpan.FromHours(1);

    /// <summary>The longest a reservation forwarded through the window waits in one request: inside the window's relay budget.</summary>
    internal static readonly TimeSpan MaxForwardedReserveWait = TimeSpan.FromSeconds(80);

    private readonly FleetLeaseTable? _table;
    private readonly FleetResourceFile? _file;
    private readonly FleetLeaseFile? _leaseFile;
    private readonly FleetHome _home;
    private volatile bool _restored;
    // Owner: a queued lease whose waiter asked to tie it to its connection (whileConnected), by lease id → client id.
    private readonly ConcurrentDictionary<string, string> _waitingOn = new(StringComparer.Ordinal);
    // Elsewhere: the same, for a lease forwarded to the owner, by lease id → (client id, process id).
    private readonly ConcurrentDictionary<string, (string ClientId, string ProcessId)> _forwardedWaits = new(StringComparer.Ordinal);
    private readonly WindowRequests _forwards;
    private readonly DesktopChangeFeed _feed;
    private readonly Func<string, bool> _isLive;
    private readonly Func<string, string?> _nameOf;
    private readonly TimeProvider _time;
    private readonly ITimer? _sweep;
    private readonly object _saveGate = new();
    // Remote mode: the leases this daemon forwarded for each of its processes, so their exit releases them.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _forwarded = new(StringComparer.Ordinal);
    // Remote mode: the processes holding a reservation made through the window, so their exit ends it.
    private readonly ConcurrentDictionary<string, byte> _forwardedReserves = new(StringComparer.Ordinal);
    // Remote mode: the terminals whose reservations are still to be given back (under _owedGate).
    private readonly object _owedGate = new();
    private readonly List<OwedBack> _owed = [];
    private readonly ITimer _owedRetry;
    // The terminals a live upgrade moved to the next daemon: they left the index here, and run on.
    private readonly ConcurrentDictionary<string, byte> _handedOver = new(StringComparer.Ordinal);

    /// <summary>
    /// A terminal that ended, and the windows that carried its give-back or are carrying it (under _owedGate). Each window
    /// reaches the owner IT knows, so each is asked.
    /// </summary>
    private sealed class OwedBack(string processId, DateTimeOffset since)
    {
        public string ProcessId => processId;
        public DateTimeOffset Since => since;
        public HashSet<string> Carried { get; } = new(StringComparer.Ordinal);
        /// <summary>One for each window that has it and has not answered.</summary>
        public List<Task> Sending { get; } = [];
    }

    internal static readonly TimeSpan OwedRetryEvery = TimeSpan.FromSeconds(30);
    /// <summary>How long a window that appears is still asked for a give-back: its computer can have been off overnight.</summary>
    internal static readonly TimeSpan OwedFor = TimeSpan.FromHours(24);
    internal const int MaxOwed = 256;

    /// <summary>The last give-back that was started (tests wait for it).</summary>
    internal Task GivenBack { get; private set; } = Task.CompletedTask;

    /// <summary>The event stream; set by the server.</summary>
    internal EventBus? Bus { get; set; }

    /// <summary>The window holding a process, preferred for its forwards. Set by the server.</summary>
    internal Func<string, string?>? HolderOf { get; set; }

    /// <summary>Whether this daemon owns the lease table (false while that is still being decided).</summary>
    internal bool IsOwner => _table is not null && _home.Owns;

    /// <summary>Who owns the table, as this daemon decided it.</summary>
    internal FleetHome Home => _home;

    internal FleetLeaseTable? Table => _table;

    /// <summary>Fleet allocation on this daemon (holds, the agent gate; the aggregator on the owner). Null when not wired.</summary>
    internal FleetAllocations? Allocations { get; }

    /// <param name="table">The lease table on a daemon that may own it (<see cref="FleetHome.MayOwn"/>); null on every other.</param>
    /// <param name="file">Where the table's resources persist; null keeps them in memory (tests).</param>
    /// <param name="home">Who owns the table; null means a daemon given a table owns it.</param>
    /// <param name="leaseFile">Where the owner's leases persist across its restart; null puts them beside <paramref name="file"/> (in memory without one).</param>
    public FleetRpcHandler(FleetLeaseTable? table, FleetResourceFile? file, DesktopChangeFeed feed,
        Func<string, bool> isLive, Func<string, string?> nameOf, TimeProvider? time = null, FleetAllocations? allocations = null,
        FleetHome? home = null, FleetLeaseFile? leaseFile = null)
    {
        _table = table;
        _home = home ?? FleetHome.Fixed(table is not null);
        _leaseFile = table is null ? null : leaseFile ?? (file is null ? null : FleetLeaseFile.Beside(file));
        _notes = _leaseFile is null ? null : FleetLeaseNotes.Beside(_leaseFile);
        Allocations = allocations;
        if (allocations is not null)
        {
            allocations.HoldChanged = AnnounceHold;
            // The panel's lease rows: this daemon's table when it owns it, else the window's copy of the owner's.
            allocations.Leases = PanelLeases;
            allocations.CurrentLeases = CurrentLeases;
            allocations.Resources = PanelResources;
            allocations.AskWindow = AskWindowAsync;
        }
        _file = file;
        _feed = feed;
        _isLive = isLive;
        _nameOf = nameOf;
        _time = time ?? TimeProvider.System;
        _forwards = new WindowRequests(feed, MaxPendingForwards);
        _owedRetry = _time.CreateTimer(CallbackGuard.ForTimer("reservation give-back", m => ServerLog.Log(m), RetryOwed), null, OwedRetryEvery, OwedRetryEvery);
        if (_table is not null)
        {
            _table.Changed = change =>
            {
                if (!_home.Owns) return;
                if (change.Type == EventTypes.FleetReleased || change.Lease.State == "held") _waitingOn.TryRemove(change.Lease.Id, out _);
                Announce(change);
                Record(change);
            };
            _sweep = _time.CreateTimer(CallbackGuard.ForTimer("lease sweep", m => ServerLog.Log(m), Sweep), null, SweepEvery, SweepEvery);
            var owner = _table;
            if (_home.Decided.IsCompleted) { if (_home.Owns) TakeOwnership(owner); }
            else _ = _home.Decided.ContinueWith(t => { if (t.IsCompletedSuccessfully && t.Result) TakeOwnership(owner); }, TaskScheduler.Default);
        }
        Register("fleet.lease", RpcWork.Plumbing, (c, r, ct) => Route(c, r, "fleet.lease", needsHolder: true, ct));
        Register("fleet.renew", RpcWork.Plumbing, (c, r, ct) => Route(c, r, "fleet.renew", needsHolder: true, ct));
        Register("fleet.release", RpcWork.Plumbing, (c, r, ct) => Route(c, r, "fleet.release", needsHolder: false, ct));
        Register("fleet.status", RpcWork.Plumbing, (c, r, ct) => Route(c, r, "fleet.status", needsHolder: false, ct));
        Register("fleet.resources", RpcWork.Plumbing, (c, r, ct) => Route(c, r, "fleet.resources", needsHolder: false, ct));
        Register("fleet.addResource", RpcWork.Plumbing, (c, r, ct) => Route(c, r, "fleet.addResource", needsHolder: false, ct));
        Register("fleet.removeResource", RpcWork.Plumbing, (c, r, ct) => Route(c, r, "fleet.removeResource", needsHolder: false, ct));
        Register("fleet.forwardResult", RpcWork.Plumbing, HandleForwardResult);
        Register("fleet.leaseRows", RpcWork.Plumbing, HandleLeaseRows);
        Register("fleet.home", RpcWork.Plumbing, async (c, r, ct) =>
        {
            await _home.OwnsAsync(ct).ConfigureAwait(false);
            await c.ReplyAsync(r, _home.Wire(aggregates: Allocations?.Aggregates == true), ct).ConfigureAwait(false);
        });
        Register("fleet.hostRead", RpcWork.Plumbing, HandleHostRead);
        Register("fleet.windowKey", RpcWork.Plumbing, HandleWindowKey);
        Register("fleet.allocation", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.allocation", ct));
        Register("fleet.subscribe", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.subscribe", ct));
        Register("fleet.unsubscribe", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.unsubscribe", ct));
        Register("fleet.reserve", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.reserve", ct));
        Register("fleet.unreserve", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.unreserve", ct));
        Register("fleet.cancel", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.cancel", ct));
        Register("fleet.retry", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.retry", ct));
        Register("fleet.stats", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.stats", ct));
        Register("fleet.overuseReply", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.overuseReply", ct));
        Register("fleet.startNow", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.startNow", ct));
        Register("fleet.prio", RpcWork.Plumbing, (c, r, ct) => RouteAllocation(c, r, "fleet.prio", ct));
    }

    public void Dispose()
    {
        _sweep?.Dispose();
        lock (_persistGate) if (_displaced) SendNotes(); // no sweep comes after this
        _owedRetry.Dispose();
        Allocations?.Dispose();
    }

    /// <summary>
    /// A client that disconnects: a window fails the forwards it was handed and ends the
    /// reservations it made as the user; a subscriber stops getting snapshots.
    /// </summary>
    public void CleanupClient(string clientId)
    {
        _forwards.ForgetWindow(clientId);
        ForgetWaiter(clientId);
        ForgetMirror(clientId);
        lock (_owedGate) foreach (var owed in _owed) owed.Carried.Remove(clientId);
        Allocations?.Unsubscribe(clientId);
        Allocations?.Holds.ReleaseHolder(WindowHolder(clientId), "window-closed");
    }

    /// <summary>The holder of a reservation the user made from a window: that window's connection.</summary>
    internal static FleetHolder WindowHolder(string clientId) => new(WindowHost, clientId, "user");

    internal const string WindowHost = "window";

    /// <summary>
    /// A process of THIS daemon left its index. On the owner its leases end now; elsewhere the leases
    /// this daemon forwarded for it are released through the window (and expire by TTL if no window
    /// takes the release).
    /// </summary>
    internal void OnProcessGone(string processId)
    {
        Allocations?.OnProcessGone(processId);
        // Also on the owner of the lease table: with a hub, reservations are another daemon's.
        if (_forwardedReserves.TryRemove(processId, out _)) GiveBack(processId);
        if (IsOwner)
        {
            _table.ReleaseHolder(new FleetHolder(FleetHolder.LocalHost, processId, null), "holder-exited");
            return;
        }
        ForwardExit(processId);
    }

    /// <summary>
    /// Terminals taken over in a live upgrade: the daemon that asked for their reservations is gone, and only it knew who had
    /// any. Each is given up on its exit; ending none is harmless.
    /// </summary>
    public void OnProcessesAdopted(IEnumerable<string> processIds)
    {
        if (Allocations?.Aggregates == true) return;
        foreach (var id in processIds) _forwardedReserves[id] = 0;
    }

    /// <summary>
    /// Terminals about to be let go to the next daemon in a live upgrade. A request of theirs that is still with a window ends
    /// after they have left the index here, which is no exit: the next daemon gives back what they hold.
    /// </summary>
    public void OnProcessesHandedOver(IEnumerable<string> processIds)
    {
        foreach (var id in processIds) _handedOver[id] = 0;
    }

    private bool HasExited(string processId) => !_isLive(processId) && !_handedOver.ContainsKey(processId);

    /// <summary>Ends every reservation of a terminal that is gone, on whichever daemon each window knows as the owner.</summary>
    private void GiveBack(string processId)
    {
        lock (_owedGate)
        {
            if (_owed.Count >= MaxOwed)
            {
                // One that a window has carried is only kept for a window that knows another owner.
                var least = Math.Max(0, _owed.FindIndex(o => o.Carried.Count > 0 && o.Sending.Count == 0));
                ServerLog.Log($"fleet: too many reservations to give back; the one of {_owed[least].ProcessId} is dropped");
                _owed.RemoveAt(least);
            }
            _owed.Add(new OwedBack(processId, _time.GetUtcNow()));
        }
        GivenBack = GiveBackOwedAsync();
    }

    /// <summary>
    /// Asks every window that has not carried them yet for the give-backs still owed. No window, one that is closing, or an
    /// owner out of reach leaves them owed: a reservation has no TTL, so nothing else would end it.
    /// </summary>
    private async Task GiveBackOwedAsync()
    {
        List<OwedBack> owed;
        lock (_owedGate)
        {
            _owed.RemoveAll(o => _time.GetUtcNow() - o.Since > OwedFor);
            if (_owed.Count == 0) return;
            owed = [.. _owed];
        }
        await Task.WhenAll(_feed.WindowsByPreference(null).Select(window => Task.Run(async () =>
        {
            foreach (var o in owed)
                if (!await CarryAsync(o, window).ConfigureAwait(false)) return;
        }))).ConfigureAwait(false);
    }

    /// <summary>The timer's turn (a driver takes it itself).</summary>
    internal void RetryOwed() => GivenBack = GiveBackOwedAsync();

    /// <summary>
    /// <paramref name="processId"/> runs again under its id (a chat that rested), and reserves: its give-back names everything
    /// the id holds, so none is sent any more, and what is on its way is over before the reservation is asked for. What was
    /// never given back ends with its next exit.
    /// </summary>
    private Task WithdrawGiveBacksAsync(string processId)
    {
        lock (_owedGate)
        {
            var sending = _owed.Where(o => o.ProcessId == processId).SelectMany(o => o.Sending).ToList();
            _owed.RemoveAll(o => o.ProcessId == processId);
            return Task.WhenAll(sending);
        }
    }

    /// <summary>One give-back through one window; false when that window carries nothing now.</summary>
    private async Task<bool> CarryAsync(OwedBack owed, string window)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_owedGate)
        {
            if (!_owed.Contains(owed)) return true;
            if (_isLive(owed.ProcessId))
            {
                // The record first, then the question again: an exit in between finds the record and gives back, or is seen here.
                _forwardedReserves[owed.ProcessId] = 0;
                if (_isLive(owed.ProcessId) || !_forwardedReserves.TryRemove(owed.ProcessId, out _))
                {
                    _owed.Remove(owed);
                    return true;
                }
            }
            if (!owed.Carried.Add(window)) return true;
            owed.Sending.Add(done.Task);
        }
        WindowRequests.Answer? answer = null;
        try
        {
            answer = await ForwardAsync("fleet.unreserve", new JsonObject { ["all"] = true }, owed.ProcessId, null, ForwardTimeout,
                CancellationToken.None, onlyWindow: window).ConfigureAwait(false);
        }
        finally
        {
            lock (_owedGate)
            {
                owed.Sending.Remove(done.Task);
                if (answer is not { Ok: true }) owed.Carried.Remove(window);
            }
            done.SetResult();
        }
        if (answer is { Ok: true }) return true;
        ServerLog.Log($"fleet: unreserve for {owed.ProcessId} not delivered ({answer?.Reason ?? "no-window"}); it is tried again");
        return false;
    }

    /// <summary>Elsewhere: what <paramref name="processId"/> leased on the owner through the window is given up (each once).</summary>
    private void ForwardExit(string processId)
    {
        if (!_forwarded.TryRemove(processId, out _)) return;
        _ = Task.Run(async () =>
        {
            var answer = await ForwardAsync("fleet.release", new JsonObject { ["all"] = true }, processId, null,
                ForwardTimeout, CancellationToken.None).ConfigureAwait(false);
            if (answer is not { Ok: true })
                ServerLog.Log($"fleet: release for exited {processId} not delivered ({answer?.Reason ?? "no-window"}); it expires by TTL");
        });
    }

    /// <summary>A refusal's text: <c>not-yours</c> says what was refused and who may do it, everything else is <see cref="Reasons"/>.</summary>
    internal static string RefusalText(string method, string reason) => (reason, method) switch
    {
        ("not-yours", "fleet.release") => "Refused: that lease belongs to another terminal; only its holder, or the user from the window, may release it",
        ("not-yours", "fleet.renew") => "Refused: that lease belongs to another terminal; only its holder may renew it",
        ("not-yours", "fleet.unreserve") => "Refused: that reservation belongs to another terminal; only its holder, or the user from the window, may end it",
        ("not-yours", "fleet.cancel") => "Refused: another terminal started that run; only it, or the user from the window, may cancel it",
        ("not-yours", "fleet.retry") => "Refused: that reservation belongs to another terminal; only its holder, or the user from the window, may retry it",
        ("not-yours", "fleet.startNow") => "Refused: another terminal queued that run; only the user, from the window, may start it now",
        ("not-yours", "fleet.prio") => "Refused: that run or project is another terminal's; only it, or the user from the window, may change its priority",
        _ => Reasons[reason],
    };

    private static Task FailAsync(ServerClient client, JsonRpcRequest request, string reason, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, RefusalText(request.Method, reason), new { reason }, ct);

    /// <summary>One of the caller's leases, as an <c>ambiguous</c> refusal lists it.</summary>
    internal sealed record HeldLease(string Id, string? Resource, string? Target, string? State, string? Reason);

    /// <summary>
    /// The <c>ambiguous</c> refusal of a release with no id: nothing was released, and the message lists
    /// the terminal's leases (ids, where, why — the caller's own, not secrets) so it can name its own.
    /// </summary>
    private static Task FailAmbiguousAsync(ServerClient client, JsonRpcRequest request, IReadOnlyList<HeldLease>? leases, CancellationToken ct)
    {
        var message = leases is { Count: > 1 } ? AmbiguousMessage(leases) : Reasons["ambiguous"];
        return client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message,
            new { reason = "ambiguous", leases = (leases ?? []).Select(l => l.Id).ToList() }, ct);
    }

    /// <summary>"this terminal holds 2 leases (lease-a on basebox-win: e2e 1234; lease-b waiting for e2e-windows); name one: ..."</summary>
    internal static string AmbiguousMessage(IReadOnlyList<HeldLease> leases)
    {
        var each = leases.Select(l =>
        {
            var where = l.State == "held" && !string.IsNullOrEmpty(l.Resource) ? $"on {l.Resource}" : $"waiting for {l.Target ?? l.Resource ?? "?"}";
            return string.IsNullOrWhiteSpace(l.Reason) ? $"{l.Id} {where}" : $"{l.Id} {where}: {l.Reason}";
        });
        return $"Refused: this terminal holds {leases.Count} leases ({string.Join("; ", each)}), and other agents in it may be using them; "
            + "name one: bctl fleet release <id>, or --all to release every one";
    }

    /// <summary>Elsewhere: the caller's leases on the owner, read through the window, for an <c>ambiguous</c> refusal's message. Null if unreadable.</summary>
    private async Task<IReadOnlyList<HeldLease>?> ForwardedLeasesOfAsync(string processId, CancellationToken ct)
    {
        var answer = await ForwardAsync("fleet.status", new JsonObject(), processId, _nameOf(processId), ForwardTimeout, ct).ConfigureAwait(false);
        if (answer is not { Ok: true, Result: { ValueKind: JsonValueKind.Object } r }
            || !r.TryGetProperty("leases", out var ls) || ls.ValueKind != JsonValueKind.Array) return null;
        var mine = new List<HeldLease>();
        foreach (var l in ls.EnumerateArray())
        {
            if (l.ValueKind != JsonValueKind.Object || !l.TryGetProperty("mine", out var m) || m.ValueKind != JsonValueKind.True) continue;
            if (Str(l, "id") is not { Length: > 0 and <= MaxIdChars } id) continue;
            mine.Add(new HeldLease(id, BoundedId(Str(l, "resource")), BoundedId(Str(l, "target")), BoundedId(Str(l, "state")),
                EventTypes.Bound(Str(l, "reason"), FleetLeaseTable.MaxReasonChars)));
        }
        return mine;
    }

    private static string? BoundedId(string? s) => EventTypes.Bound(s, MaxIdChars);

    /// <summary>The ids a release's answer says it ended (<c>{released: [{id}]}</c>).</summary>
    private static IEnumerable<string> ReleasedIds(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } r || !r.TryGetProperty("released", out var rel) || rel.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var l in rel.EnumerateArray())
            if (l.ValueKind == JsonValueKind.Object && Str(l, "id") is { Length: > 0 } id) yield return id;
    }

    private static string ReasonOrFailed(string? reason) => reason is not null && Reasons.ContainsKey(reason) ? reason : "failed";

    // ---- routing ----------------------------------------------------------------------------------

    private async Task Route(ServerClient client, JsonRpcRequest request, string method, bool needsHolder, CancellationToken ct)
    {
        if (request.GetStringParam(ProcessTokens.Param) is null) client.TryDeclareWindow(request);
        if (_table is not null && await _home.OwnsAsync(ct).ConfigureAwait(false))
        {
            // Not before the owner has taken its table on: the leases its last run held are not in it yet.
            await _taken.Task.WaitAsync(ct).ConfigureAwait(false);
#if STATEWALK_SEAMS
            StatewalkSeams.At("fleet.route.owned");
#endif
            await OwnAsync(client, request, method, needsHolder, ct).ConfigureAwait(false);
            return;
        }

        await ForwardFromHereAsync(client, request, method, needsHolder, ct).ConfigureAwait(false);
    }

    /// <summary>Not the owner: prove the caller here, then hand the request to a window to perform on the owner.</summary>
    private async Task ForwardFromHereAsync(ServerClient client, JsonRpcRequest request, string method, bool needsHolder, CancellationToken ct)
    {
        var callerPid = CallerIdentity.Of(client, request).ProcessId;
        if (callerPid is not null && !_isLive(callerPid)) callerPid = null;
        if (needsHolder && callerPid is null) { await FailAsync(client, request, "no-identity", ct); return; }
        // These act on what belongs to a terminal, so the terminal that asks is proven here first.
        if (method is "fleet.release" or "fleet.unreserve" or "fleet.cancel" or "fleet.overuseReply" or "fleet.prio" or "fleet.startNow" && callerPid is null)
        { await FailAsync(client, request, "no-identity", ct); return; }

        var args = new JsonObject();
        foreach (var f in ForwardFields)
            if (request.GetParam(f) is { } v && v.ValueKind != JsonValueKind.Null) args[f] = JsonNode.Parse(v.GetRawText());
        // The owner cannot see this host's terminals: which project the caller's is filed under is this daemon's to say.
        if (method == "fleet.prio" && callerPid is not null && ProjectOf?.Invoke(callerPid) is { } filedUnder) args[CallerProjectParam] = filedUnder;
        var wait = method == "fleet.reserve" ? ReserveWaitOf(request, MaxForwardedReserveWait) : WaitOf(request);
        if (method == "fleet.reserve" && wait is { } w) args["waitMs"] = (long)w.TotalMilliseconds;
        var timeout = ForwardTimeout + (wait ?? TimeSpan.Zero);
        // A waiter that asks about its lease again is its waiter from now, not from the answer: a renew long-polls
        // the owner for up to 25 s, and the cleanup of the connection it replaced (a redial) found the lease still
        // tied to the old one, scheduled its release after the 20 s grace, and gave the place up under the poll.
        if (callerPid is not null && method == "fleet.renew" && WhileConnected(request)
            && request.GetStringParam("leaseId") is { Length: > 0 and <= MaxIdChars } waitedOn)
            TieForwardedWait(waitedOn, client.Id, callerPid);
#if STATEWALK_SEAMS
        StatewalkSeams.At("fleet.forward.sent");
#endif
        var reserving = method == "fleet.reserve" ? callerPid : null;
        // Before it is asked: a request that ends without an answer can still have been granted, and its exit must end that too.
        if (reserving is not null) _forwardedReserves[reserving] = 0;
        WindowRequests.Answer? answer;
        try
        {
            if (reserving is not null) await WithdrawGiveBacksAsync(reserving).WaitAsync(ct).ConfigureAwait(false);
            answer = await ForwardAsync(method, args, callerPid, callerPid is null ? null : _nameOf(callerPid), timeout, ct).ConfigureAwait(false);
        }
        finally
        {
            // The caller can have exited while its request was with the owner (a reservation waits up to 80 s), and its give-back
            // got there before the grant. The record stays: the terminal leaves the index before OnProcessGone runs, and a grant
            // in between is that one's to give back.
            if (reserving is not null && HasExited(reserving)) GiveBack(reserving);
        }
        if (answer is null) { await FailAsync(client, request, "no-window", ct); return; }
        if (!answer.Ok && answer.Reason == "ambiguous" && method == "fleet.release" && callerPid is not null)
        {
            await FailAmbiguousAsync(client, request, await ForwardedLeasesOfAsync(callerPid, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            return;
        }
        if (!answer.Ok) { await FailAsync(client, request, ReasonOrFailed(answer.Reason), ct); return; }
        if (callerPid is not null) Track(callerPid, method, args, answer.Result);
        if (callerPid is not null) TrackWait(client.Id, callerPid, method, request, answer.Result);
        // The same for a lease, which is only known by its answer.
        if (callerPid is not null && method == "fleet.lease" && HasExited(callerPid)) ForwardExit(callerPid);
        await client.ReplyAsync(request, answer.Result, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks a window to read <paramref name="what"/> from the machine at <paramref name="uri"/>, over the connection it holds
    /// (<c>fleet.forwardRequested {plane: "host"}</c>). A window that holds none, or is too old to know the question, refuses at once.
    /// </summary>
    private Task<WindowRequests.Answer?> AskWindowAsync(string uri, string what, IReadOnlyList<int>? pids, CancellationToken ct) =>
        !_feed.HasWindow ? Task.FromResult<WindowRequests.Answer?>(null)
            : _forwards.SendAsync("fleet.forwardRequested", id => new
            {
                forwardId = id,
                method = "fleet.hostRead",
                plane = "host",
                @params = new { uri, what, pids },
                timeoutMs = (long)FleetHostReader.AnswerTimeout.TotalMilliseconds,
            }, FleetHostReader.AnswerTimeout, preferWindow: null, ct);

    /// <summary>
    /// <c>fleet.hostRead {what, pids?}</c>: one read of THIS host's tman, disk or processes (<c>proc</c>, the chains of at most
    /// <see cref="FleetHostRead.MaxProcPids"/> pids), for the window that asked another daemon's question.
    /// </summary>
    private async Task HandleHostRead(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (!client.IsLocalWindow) { await FailAsync(client, request, "no-identity", ct); return; }
        if (Allocations?.Poller(Allocations.LocalMachine)?.Transport is not { } local) { await FailAsync(client, request, "not-here", ct); return; }
        var what = request.GetStringParam("what") ?? "";
        if (what == FleetHostRead.Proc)
        {
            if (FleetHostRead.ProcPidsOf(request.GetParam("pids")) is not { } pids) { await FailAsync(client, request, "bad-request", ct); return; }
            if (await FleetHostRead.ProcHereAsync(pids, ct).ConfigureAwait(false) is { } read) await client.ReplyAsync(request, read, ct).ConfigureAwait(false);
            else await FailAsync(client, request, "not-here", ct);
            return;
        }
        if (await FleetHostRead.HereAsync(what, local).ConfigureAwait(false) is { } answer)
            await client.ReplyAsync(request, answer, ct).ConfigureAwait(false);
        else await FailAsync(client, request, "bad-request", ct);
    }

    private Task<WindowRequests.Answer?> ForwardAsync(string method, JsonObject args, string? processId, string? processName,
        TimeSpan timeout, CancellationToken ct, string? onlyWindow = null)
    {
        if (!_feed.HasWindow) return Task.FromResult<WindowRequests.Answer?>(null);
        var prefer = processId is not null ? HolderOf?.Invoke(processId) : null;
        return _forwards.SendAsync("fleet.forwardRequested", id => new
        {
            forwardId = id,
            method,
            plane = PlaneOf(method),
            @params = args,
            processId,
            processName = EventTypes.Bound(processName, 128),
            timeoutMs = (long)timeout.TotalMilliseconds,
        }, timeout, prefer, ct, onlyWindow);
    }

    /// <summary>
    /// Which daemon a forwarded method belongs to, said to the window as <c>fleet.forwardRequested</c>'s
    /// <c>plane</c>: <c>allocation</c> for what lives with the aggregator (FleetAllocations.Aggregates —
    /// the snapshot, reservations and cancels on other machines, run history, over-use incidents),
    /// <c>lease</c> for the lease table's home. They are different daemons when the inventory names a hub
    /// (the hub owns the table, the window's local daemon aggregates), so the window must not send both
    /// to one: an over-use reply sent to the hub's lease home came straight back as <c>unreachable</c>.
    /// </summary>
    internal static string PlaneOf(string method) =>
        method is "fleet.allocation" or "fleet.reserve" or "fleet.unreserve" or "fleet.cancel" or "fleet.stats" or "fleet.overuseReply"
            or "fleet.startNow" or "fleet.prio"
            ? "allocation"
            : "lease";

    /// <summary>Remembers (or forgets) what this daemon's process holds on the owner, for its exit.</summary>
    private void Track(string processId, string method, JsonObject args, JsonElement? result)
    {
        if (method == "fleet.lease" && result is { ValueKind: JsonValueKind.Object } r
            && r.TryGetProperty("lease", out var l) && l.TryGetProperty("id", out var id) && id.GetString() is { } leaseId)
            _forwarded.GetOrAdd(processId, _ => new(StringComparer.Ordinal))[leaseId] = 0;
        else if (method == "fleet.release" && _forwarded.TryGetValue(processId, out var set))
        {
            if (args["all"]?.GetValueKind() == JsonValueKind.True) set.Clear();
            else if (args["leaseId"]?.GetValue<string>() is { } leaseId2) set.TryRemove(leaseId2, out _);
            // A release that named no lease ({only}) says in its answer which one it ended.
            foreach (var released in ReleasedIds(result)) set.TryRemove(released, out _);
            if (set.IsEmpty) _forwarded.TryRemove(processId, out _);
        }
    }

    /// <summary><c>fleet.forwardResult {forwardId, ok, result?, reason?}</c> → <c>{settled}</c>. Only the window it was handed to settles it.</summary>
    private async Task HandleForwardResult(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var forwardId = request.GetStringParam("forwardId");
        if (string.IsNullOrEmpty(forwardId) || forwardId.Length > MaxIdChars)
        {
            await FailAsync(client, request, "bad-request", ct);
            return;
        }
        var ok = request.GetParam("ok") is { ValueKind: JsonValueKind.True };
        var result = request.GetParam("result");
        WindowRequests.Answer answer = ok && result is { } re && re.GetRawText().Length <= MaxResultBytes
            ? new(true, re.Clone(), null)
            : new(false, null, ok ? "failed" : ReasonOrFailed(request.GetStringParam("reason")));
        var settled = _forwards.Complete(client.Id, forwardId, answer);
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { settled }, ct);
    }

    // ---- the owner --------------------------------------------------------------------------------

    /// <summary>
    /// Who a request on the owner is for: a window's <c>onBehalfOf</c> (a remote host's process its
    /// daemon proved), else the local process its token proves. Null, with a reason, otherwise.
    /// </summary>
    private (FleetHolder? Holder, string? Refusal) HolderFor(ServerClient client, JsonRpcRequest request)
    {
        if (request.GetParam("onBehalfOf") is { ValueKind: JsonValueKind.Object } behalf)
        {
            // Only the desktop window relays for a remote host's process; a remote window speaks for nobody.
            if (!client.IsLocalWindow) return (null, "no-identity");
            var host = Str(behalf, "host");
            var pid = Str(behalf, "processId");
            // A window speaks for remote hosts only: a local terminal proves itself with its own token.
            if (string.IsNullOrWhiteSpace(host) || host.Length > MaxHostChars
                || string.Equals(host, FleetHolder.LocalHost, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(pid) || pid.Length > MaxIdChars)
                return (null, "bad-request");
            var address = Str(behalf, "address");
            var hostId = Str(behalf, "hostId");
            return (new FleetHolder(host, pid, EventTypes.Bound(Str(behalf, "name"), 128))
            {
                Address = address is { Length: > 0 and <= MaxHostChars } ? address : host,
                HostId = DeliveryStore.IsHostId(hostId) ? hostId : null,
            }, null);
        }
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is { } own && _isLive(own))
            return (new FleetHolder(FleetHolder.LocalHost, own, EventTypes.Bound(_nameOf(own), 128)), null);
        return (null, "no-identity");
    }

    /// <summary>Why a lease that is asked about is not here: a waiter's ended when this daemon lost its path.</summary>
    private string NotFound => _table!.Stopped ? FleetLeaseTable.Displaced : "not-found";

    private async Task OwnAsync(ServerClient client, JsonRpcRequest request, string method, bool needsHolder, CancellationToken ct)
    {
        var table = _table!;
        var (holder, refusal) = HolderFor(client, request);
        if (needsHolder && holder is null) { await FailAsync(client, request, refusal ?? "no-identity", ct); return; }

        switch (method)
        {
            case "fleet.lease":
            {
                var target = request.GetStringParam("target");
                if (!FleetLeaseTable.IsName(target)) { await FailAsync(client, request, "bad-request", ct); return; }
#if STATEWALK_SEAMS
                StatewalkSeams.At("fleet.lease.proven");
#endif
                var (lease, error) = table.Request(holder!, target!, request.GetStringParam("reason"), TtlOf(request));
                if (error is not null) { await FailAsync(client, request, error, ct); return; }
#if STATEWALK_SEAMS
                StatewalkSeams.At("fleet.lease.inserted");
#endif
                // The holder was proven live before the request went in, and its terminal can have exited in
                // between: OnProcessGone then ended every lease it had — none yet — and this one would be held
                // by nobody until its TTL ran out. A process leaves the index before OnProcessGone runs, so asking
                // again now, after the lease is in the table, misses no exit: one before this answer is seen
                // here, one after it ends the lease itself.
                if (holder!.Host == FleetHolder.LocalHost && !_isLive(holder.ProcessId))
                {
                    table.ReleaseHolder(holder, "holder-exited");
                    await FailAsync(client, request, "no-identity", ct);
                    return;
                }
                BindWaiter(client, request, lease!);
                await client.ReplyAsync(request, new { lease = Wire(lease!, holder) }, ct);
                return;
            }
            case "fleet.renew":
            {
                var leaseId = request.GetStringParam("leaseId");
                if (string.IsNullOrEmpty(leaseId) || leaseId.Length > MaxIdChars) { await FailAsync(client, request, "bad-request", ct); return; }
                bool? active = request.GetParam("active") is { ValueKind: JsonValueKind.True or JsonValueKind.False } a ? a.GetBoolean() : null;
                FleetLeaseView? lease;
                string? error;
                // Renewed and tied as one step against a waiter's untie-and-shorten (ForgetWaiter).
                lock (_waiterGate)
                {
                    (lease, error) = table.Renew(leaseId, holder!, TtlOf(request), active);
                    if (error is null) BindWaiter(client, request, lease!);
                }
                if (error is not null) { await FailAsync(client, request, error == "not-found" ? NotFound : error, ct); return; }
                RecordRenewal(leaseId, active);
                if (WaitOf(request) is { } wait && lease!.State == "queued")
                {
                    await table.WaitForGrantAsync(leaseId, wait, ct).ConfigureAwait(false);
                    lease = table.Get(leaseId);
                    if (lease is null) { await FailAsync(client, request, NotFound, ct); return; }
                }
                await client.ReplyAsync(request, new { lease = Wire(lease!, holder) }, ct);
                return;
            }
            case "fleet.release":
            {
                // Releasing another's lease as the user happens at the computer: a remote window cannot.
                var byUser = client.IsLocalWindow && request.GetStringParam("force") == "user" && request.GetParam("onBehalfOf") is null;
                if (holder is null && !byUser) { await FailAsync(client, request, refusal ?? "no-identity", ct); return; }
                if (request.GetParam("all") is { ValueKind: JsonValueKind.True })
                {
                    if (holder is null) { await FailAsync(client, request, "bad-request", ct); return; }
                    var all = table.ReleaseHolder(holder, "released");
                    await client.ReplyAsync(request, new { released = all.Select(l => Wire(l, holder)).ToList() }, ct);
                    return;
                }
                if (request.GetParam("only") is { ValueKind: JsonValueKind.True } && request.GetStringParam("leaseId") is null)
                {
                    // No id: this terminal's one lease. Several agents can share a terminal (and its
                    // token), so with more than one it cannot be told which is the caller's: refuse.
                    if (holder is null) { await FailAsync(client, request, "bad-request", ct); return; }
                    var (one, holding) = table.ReleaseOnly(holder, "released");
                    if (holding.Count > 1)
                    {
                        await FailAmbiguousAsync(client, request,
                            holding.Select(l => new HeldLease(l.Id, l.Resource, l.Target, l.State, l.Reason)).ToList(), ct);
                        return;
                    }
                    await client.ReplyAsync(request, new { released = one is null ? Array.Empty<object>() : new object[] { Wire(one, holder) } }, ct);
                    return;
                }
                var leaseId = request.GetStringParam("leaseId");
                if (string.IsNullOrEmpty(leaseId) || leaseId.Length > MaxIdChars) { await FailAsync(client, request, "bad-request", ct); return; }
                var (lease, error) = table.Release(leaseId, holder, byUser);
                if (error is not null) { await FailAsync(client, request, error, ct); return; }
                await client.ReplyAsync(request, new { released = new[] { Wire(lease!, holder) } }, ct);
                return;
            }
            case "fleet.status":
            {
                var leases = table.Leases();
                await client.ReplyAsync(request, new
                {
                    owner = Environment.MachineName,
                    resources = table.Resources.Select(r => new
                    {
                        name = r.Name, kind = r.Kind, capacity = r.Capacity,
                        held = leases.Where(l => l.State == "held" && string.Equals(l.Resource, r.Name, StringComparison.OrdinalIgnoreCase))
                            .Select(l => l.Id).ToList(),
                    }).ToList(),
                    leases = leases.Select(l => Wire(l, holder)).ToList(),
                }, ct);
                return;
            }
            case "fleet.resources":
                await client.ReplyAsync(request, new { resources = ResourcesWire(table) }, ct);
                return;
            case "fleet.addResource":
            {
                var name = request.GetStringParam("name");
                var kind = request.GetStringParam("kind");
                var capacity = GetIntParam(request, "capacity") ?? 1;
                if (name is null || kind is null) { await FailAsync(client, request, "bad-request", ct); return; }
                var resource = new FleetResource(name, kind, capacity);
                if (FleetLeaseTable.Validate(resource) is not null) { await FailAsync(client, request, "invalid", ct); return; }
                string? problem;
                lock (_saveGate)
                {
                    problem = table.AddResource(resource);
                    if (problem is null) _file?.Save(table.Resources); // it applies now; one that is not on disk yet is said by UnsavedChoices
                }
                if (problem is not null) { await FailAsync(client, request, problem == FleetLeaseTable.Displaced ? problem : problem.StartsWith("At most", StringComparison.Ordinal) ? "busy" : "in-use", ct); return; }
                await client.ReplyAsync(request, new { resources = ResourcesWire(table) }, ct);
                return;
            }
            case "fleet.removeResource":
            {
                var name = request.GetStringParam("name");
                if (!FleetLeaseTable.IsName(name)) { await FailAsync(client, request, "bad-request", ct); return; }
                bool removed; string? problem;
                lock (_saveGate)
                {
                    (removed, problem) = table.RemoveResource(name!);
                    if (removed) _file?.Save(table.Resources);
                }
                if (problem is not null) { await FailAsync(client, request, problem, ct); return; }
                await client.ReplyAsync(request, new { removed, resources = ResourcesWire(table) }, ct);
                return;
            }
        }
    }

    private static List<object> ResourcesWire(FleetLeaseTable table) =>
        table.Resources.Select(r => (object)new { name = r.Name, kind = r.Kind, capacity = r.Capacity }).ToList();

    /// <summary>A lease as every reply and the window see it. <c>mine</c> is relative to the asking holder.</summary>
    internal static object Wire(FleetLeaseView l, FleetHolder? asking) => new
    {
        id = l.Id,
        target = l.Target,
        resource = l.Resource,
        kind = l.Kind,
        state = l.State,
        reason = l.Reason,
        holder = new { host = l.Holder.Host, processId = l.Holder.ProcessId, name = l.Holder.Name },
        requestedAt = l.RequestedAt.ToUnixTimeMilliseconds(),
        grantedAt = l.GrantedAt?.ToUnixTimeMilliseconds(),
        expiresAt = l.ExpiresAt.ToUnixTimeMilliseconds(),
        position = l.Position,
        mine = asking is not null && l.Holder.SameAs(asking),
        measured = l.Measured,
        quietSince = l.QuietSince?.ToUnixTimeMilliseconds(),
    };

    private void Announce(FleetChange change)
    {
        var l = change.Lease;
        var subject = l.Holder.Host == FleetHolder.LocalHost ? new EventSubject(l.Holder.ProcessId) : EventSubject.None;
        Bus?.Emit(change.Type, subject, new
        {
            leaseId = l.Id,
            resource = l.Resource,
            kind = l.Kind,
            target = l.Target,
            state = change.Type == EventTypes.FleetReleased ? "ended" : l.State,
            holderHost = l.Holder.Host,
            holderProcessId = l.Holder.ProcessId,
            holderName = l.Holder.Name,
            // The log on disk keeps this in place of the name, which can be a command line (BeagleEvent.FreeText).
            holderProgram = l.Holder.Host == FleetHolder.LocalHost ? ProgramOf?.Invoke(l.Holder.ProcessId) : null,
            reason = l.Reason,
            why = change.Why,
        }, freeText: ["holderName", "reason"]);
    }

    private static TimeSpan? TtlOf(JsonRpcRequest request) =>
        request.GetParam("ttlMs") is { ValueKind: JsonValueKind.Number } t && t.TryGetDouble(out var ms) && ms > 0 && !double.IsNaN(ms)
            ? TimeSpan.FromMilliseconds(Math.Min(ms, FleetLeaseTable.MaxTtl.TotalMilliseconds))
            : null;

    private static TimeSpan? WaitOf(JsonRpcRequest request) =>
        request.GetParam("waitMs") is { ValueKind: JsonValueKind.Number } t && t.TryGetDouble(out var ms) && ms > 0 && !double.IsNaN(ms)
            ? TimeSpan.FromMilliseconds(Math.Min(ms, MaxWait.TotalMilliseconds))
            : null;

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
