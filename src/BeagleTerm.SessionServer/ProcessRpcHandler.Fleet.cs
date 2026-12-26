using System.Text.Json;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Provenance;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The spawn's side of fleet allocation (docs/features/fleet-allocation.md, contract "Enforcement
/// inside BeagleTerm"). The daemon decides from facts: what program is being started (an agent CLI
/// it recognises, <see cref="ActivityClassifier.IsAgentProgram"/>) and who is starting it
/// (<c>launch</c>: <c>operation</c> for <c>bctl op start</c>, <c>template</c>, <c>rerun</c> for a
/// Checks rerun). A command the user types gets no <c>launch</c> and is never wrapped.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>Fleet allocation on this daemon; null when off (test daemons, <c>BEAGLE_FLEET=off</c>).</summary>
    internal FleetAllocations? Allocations
    {
        get;
        set
        {
            field = value;
            ServiceRuns = value is null ? null : new FleetServiceRuns(value);
        }
    }

    /// <summary>This host's tman as what restarts its services; null when this daemon asks no tman.</summary>
    internal Addons.IServiceRunner? ServiceRuns { get; private set; }

    /// <summary>Whether a live process was started as a tman run: what became of the start, not what tman could do before or after it.</summary>
    internal bool IsTmanRun(string processId) => TryGetLiveProcess(processId, out var p) && p.Model.Command == TmanExec.LocalTman;

    /// <summary>Spawns refused because their slot wait ended, kept for "Start again" (<c>respawnOf</c>).</summary>
    internal RefusedSpawns RefusedSpawns { get; } = new();

    internal static readonly IReadOnlySet<string> Launchers = new HashSet<string>(StringComparer.Ordinal) { "operation", "template", "rerun", "addon" };

    /// <summary>The person asked for this at a window: no agent, launcher or relay did (<see cref="SpawnAdmission"/>).</summary>
    internal static bool StartedByThePerson(ServerClient client, JsonRpcRequest request) =>
        SpawnAdmission.Decide(CallerIdentity.Of(client, request), request) == SpawnAdmission.Rule.StartsAtOnce;

    private const string SlotCancelled = "Cancelled while waiting for an agent slot";

    /// <summary>What the fleet decided for one spawn.</summary>
    internal sealed class FleetAdmission
    {
        public static FleetAdmission Plain(string command, string[]? args) => new() { Command = command, Args = args };

        public required string Command { get; init; }
        public string[]? Args { get; init; }
        public bool Refused { get; init; }
        /// <summary>What a request that waited for this one is told (<see cref="TileStarts"/>).</summary>
        public (string Reason, string? Why, string Message)? Refusal { get; init; }
        public bool Wrapped { get; init; }
        public object? Wire { get; init; }
        internal FleetHold? Slot { get; init; }
        internal string? WrapToken { get; init; }
        /// <summary>A service: the next server starts it by its declaration, so tman must not leave a command to resume it in the terminal.</summary>
        internal bool NoResume { get; init; }
        internal FleetAllocations? Fleet { get; init; }

        public void Bind(string processId)
        {
            if (Slot is not null) Fleet?.Holds.Bind(Slot, processId);
            if (WrapToken is not null) Fleet?.BindWrapped(WrapToken, processId);
        }

        public void Abandon()
        {
            if (Slot is not null) Fleet?.Holds.Release(Slot.Id, "spawn-failed");
        }
    }

    /// <summary>
    /// Takes an agent slot for an agent program (waiting for tman's admission, telling the requesting
    /// client <c>process.slotWaiting</c> while it waits), or wraps a launcher-started command in
    /// <c>tman run</c>. Replies with the refusal itself when the wait was cancelled. <c>fleet: false</c>
    /// on the request opts a spawn out (a restart of something that already holds its slot).
    /// </summary>
    private async Task<FleetAdmission> AdmitThroughFleetAsync(ServerClient client, JsonRpcRequest request, string sessionManagerId,
        string command, string[]? args, IReadOnlyDictionary<string, string>? extraEnv, CancellationToken ct)
    {
        var fleet = Allocations;
        if (fleet is null || request.GetParam("fleet") is { ValueKind: JsonValueKind.False }) return FleetAdmission.Plain(command, args);
        var program = ActivityClassifier.ProgramName(command)?.ToLowerInvariant();
        var launch = request.GetStringParam("launch");

        if (ActivityClassifier.IsAgentProgram(program))
        {
            var caller = CallerIdentity.Of(client, request);
            var spawner = caller.ProcessId;
            var parent = extraEnv?.GetValueOrDefault(ReportToEnvVar) is { Length: > 0 } reportTo ? reportTo : spawner;
            var correlationId = request.GetStringParam("correlationId");
            var startRule = SpawnAdmission.Decide(caller, request);
            // The terminal it came from: the proven spawner, else the tab whose shell it was typed in (its manager's key).
            var shellKey = _sessionManagers.TryGetValue(sessionManagerId, out var shell) ? SessionManagerRegistry.SessionKeyOf(shell.IndexKey) : null;
            var from = spawner ?? (OriginStamp.IsProcessId(shellKey) ? shellKey : null);
            var outcome = await fleet.AdmitAgentAsync(program!, EventTypes.Bound(request.GetStringParam("name"), 64) ?? program, parent,
                holder: null,
                onWaiting: (hold, retaken) => client.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.slotWaiting", new
                {
                    sessionManagerId,
                    correlationId,
                    allocationId = hold.Id,
                    host = fleet.LocalMachine,
                    queue = hold.BookedQueue,
                    position = hold.Position,
                    program, // the program name only, never its arguments
                    // Set once, on the notice after a re-take: slots-added | room | retry.
                    retaken,
                }), CancellationToken.None), ct,
                waits: startRule == SpawnAdmission.Rule.Waits,
                origin: from is null ? null : OriginStamp.Origin(from)).ConfigureAwait(false);
            if (!outcome.Start)
            {
                // The requesting client may be the one that went: the reply is best effort, never a throw.
                // What it asked for is kept, so the window can start it again exactly (respawnOf).
                if (!ct.IsCancellationRequested)
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                        SlotCancelled, new
                        {
                            reason = "slot-cancelled",
                            why = outcome.Why,
                            respawnId = RefusedSpawns.Remember(client.Id, request.Params),
                        }, CancellationToken.None);
                return new FleetAdmission { Command = command, Args = args, Refused = true, Refusal = ("slot-cancelled", outcome.Why, SlotCancelled) };
            }
            return new FleetAdmission
            {
                Command = command,
                Args = args,
                Slot = outcome.Hold,
                Fleet = fleet,
                Wire = outcome.Hold is { } h
                    ? new { kind = "agent", allocationId = h.Id, queue = h.BookedQueue, host = fleet.LocalMachine, note = outcome.Note }
                    : outcome.Note is { } note ? new { kind = "agent", note, host = fleet.LocalMachine } : null,
            };
        }

        // A Windows shell is a name only the spawn resolves; tman could not run it, and it is nobody's build.
        if (launch is not null && Launchers.Contains(launch) && !WindowsShells.WindowsShellCommand.Is(command))
        {
            var token = Guid.NewGuid().ToString("N")[..12];
            // An add-on (Addons/AddonSupervisor) is long-lived by definition, and the only launch with a booking of its own.
            // Only the daemon's own: its run name replaces the copy under that name, which no client may do to an add-on.
            var addon = launch == "addon" && client.IsDaemonSelf;
            var longLived = LaunchBooking.IsLongLived(addon || request.GetParam("longLived") is { ValueKind: JsonValueKind.True },
                request.GetStringParam("cwd"), program, args, Capabilities.Serve.ServeHost.Current);
            var service = addon ? LaunchBooking.Service.From(request.GetParam("service")) : null;
            if (fleet.WrapForQueue(command, args, request.GetStringParam("kind"), request.GetStringParam("name"), token, longLived, service) is { } w)
                return new FleetAdmission
                {
                    Command = w.Command,
                    Args = w.Args,
                    Wrapped = true,
                    WrapToken = token,
                    NoResume = service?.Restart is not null,
                    Fleet = fleet,
                    Wire = new { kind = w.Kind, queue = w.Queue, host = fleet.LocalMachine, wrapped = true, longLived },
                };
        }
        return FleetAdmission.Plain(command, args);
    }

    /// <summary>The terminals of this daemon running an agent CLI, for the fleet's agents tree.</summary>
    internal IReadOnlyList<FleetAgentFact> FleetAgentFacts()
    {
        var now = DateTime.UtcNow;
        var list = new List<FleetAgentFact>();
        foreach (var p in LiveProcesses())
        {
            string? activity;
            try
            {
                activity = ActivityWord(Shown(p.Id, p.CurrentActivity(now)?.State, null).State);
            }
            catch (Exception) { activity = null; }
            var tool = p.DetectedAgent;
            if (tool is null) continue;
            list.Add(new FleetAgentFact(p.Id, NameOf(p.Id) ?? tool, tool, activity,
                _provenParent.GetValueOrDefault(p.Id), _panes.SessionLeaderOf(p.Id), null));
            if (list.Count >= 512) break;
        }
        return list;
    }

    /// <summary>
    /// The adopter books the agent slots of the terminals it was handed, once the donor (which gave them back) has
    /// gone: <see cref="FleetAllocations.BookAdoptedSlotsAsync"/>. Null when fleet allocation is off here.
    /// </summary>
    internal Task? BookAdoptedSlots(IEnumerable<HandedProcess> handed, int donorPid)
    {
        if (Allocations is not { } allocations) return null;
        var slots = handed.Where(h => h.AgentSlot is not null).Select(h => (h.Id, h.AgentSlot!)).ToList();
        return allocations.BookAdoptedSlotsAsync(slots, donorPid,
            id => TryGetLiveProcess(id, out _));
    }

    /// <summary>
    /// The donor, once its successor serves: hands the agent slots of the terminals it hands over to the successor's
    /// pid in tman (<see cref="FleetAllocations.TransferHandedOverAsync"/>), bounded so a stuck tman never holds the
    /// handover; what did not move is given back by <see cref="ForgetHandedOver"/> as before.
    /// </summary>
    internal async Task HandSlotsToAsync(IEnumerable<HandedProcess> handed, int adopterPid)
    {
        if (Allocations is not { } allocations || adopterPid <= 0) return;
        using var cts = new CancellationTokenSource(SlotHandoverBound);
        try { await allocations.TransferHandedOverAsync(handed.Select(p => p.AgentSlot?.TmanId).OfType<string>(), adopterPid, cts.Token).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"live-upgrade: handing agent slots on: {ex.GetType().Name}"); }
    }

    /// <summary>How long the donor spends handing slots on before it lets go of its terminals regardless.</summary>
    internal static readonly TimeSpan SlotHandoverBound = TimeSpan.FromSeconds(20);
}
