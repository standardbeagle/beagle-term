using System.Globalization;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/lease-stuck.kdl over one FleetRpcHandler with a lease table (runner-a) and the check for leases that look stuck
/// (FleetStuckLeases) reading that table, on a test clock.
///
/// Bindings: every 30 s of test time the holder's terminal renews (fleet.renew {active}) as bctl does, the fake tman shows its run
/// or none, and the check ticks; silence = 45 min of active: false, commandWorks = one renewal with active: true, quarterHour = 16 min;
/// runStarts (with active: true: starting it is work) / runEnds = a run on runner-b that the holder's terminal owns; agentWaits = fleet.lease from a second terminal, which
/// gives up again when the command or the run works; replies = fleet.overuseReply {incident} from the holder's terminal;
/// userLeavesIt = the window's answer to the question the check posted (FleetStuckLeases.TryAnswer); leaseEnds = fleet.release.
/// Observed: the mark on the lease's row (FleetStuckLeases.Annotate), the notes sent and the questions up.
/// </summary>
sealed class StuckLeaseDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-held-by-a-command";
    private const string Resource = "runner-a";
    private static readonly TimeSpan Beat = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-24T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly string _dir;
    private readonly FleetAllocations _alloc;
    private readonly FleetRpcHandler _handler;
    private readonly FleetStuckLeases _check;
    private readonly Peer _holderPeer = new();
    private readonly Peer _waiterPeer = new();
    private readonly string _holder = "sw-holder-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _waiter = "sw-waiter-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _holderToken;
    private readonly string _waiterToken;
    private readonly List<string> _notes = [];
    private readonly List<OveruseQuestion> _open = [];
    private string _lease = "";
    private string? _waiting;
    private bool _run;
    private long _runAt;
    private string? _lastIncident;

    public StuckLeaseDriver(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        _holderToken = ProcessTokens.Issue(_holder);
        _waiterToken = ProcessTokens.Issue(_waiter);
        _alloc = new FleetAllocations(aggregates: true, inventoryPath: null, transportOf: s => new NoTransport(s.Name), time: _time,
            startPolling: false, localName: "statewalk-hub");
        _handler = new FleetRpcHandler(new FleetLeaseTable(_time, [new FleetResource(Resource, "e2e", 1)]),
            new FleetResourceFile(Path.Combine(dir, "fleet-resources.json")), new DesktopChangeFeed(),
            pid => pid == _holder || pid == _waiter, pid => pid == _holder ? "holder" : "waiter", _time, _alloc);
        _check = new FleetStuckLeases(new Host(this), _time, startTimer: false);
        _alloc.UseStuckLeases(_check);
    }

    public async Task<Reply?> StartAsync()
    {
        var frame = await Rpc.CallAsync(_handler, _holderPeer, "fleet.lease",
            new JsonObject { ["target"] = Resource, ["callerToken"] = _holderToken });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"fleet.lease was refused: {refused.Code}");
        _lease = frame.GetProperty("result").GetProperty("lease").GetProperty("id").GetString()!;
        // Its command works for a while first, so the check has watched the lease long enough to speak.
        return await BeatAsync(TimeSpan.FromMinutes(12), active: true);
    }

    public void Dispose()
    {
        _handler.Dispose();
        _check.Dispose();
        ProcessTokens.Revoke(_holder);
        ProcessTokens.Revoke(_waiter);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private async Task<Reply?> BeatAsync(TimeSpan span, bool active)
    {
        for (var left = span; left > TimeSpan.Zero; left -= Beat)
        {
            _time.Advance(Beat);
            var frame = await Rpc.CallAsync(_handler, _holderPeer, "fleet.renew",
                new JsonObject { ["leaseId"] = _lease, ["ttlMs"] = 120_000, ["active"] = active, ["callerToken"] = _holderToken });
            if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"fleet.renew was refused: {refused.Code}");
            if (_waiting is { } w)
                await Rpc.CallAsync(_handler, _waiterPeer, "fleet.renew", new JsonObject { ["leaseId"] = w, ["ttlMs"] = 120_000, ["callerToken"] = _waiterToken });
            await _check.TickAsync(CancellationToken.None);
        }
        return null;
    }

    private async Task WaiterGoesAsync()
    {
        if (_waiting is not { } w) return;
        _waiting = null;
        await Rpc.CallAsync(_handler, _waiterPeer, "fleet.release", new JsonObject { ["leaseId"] = w, ["callerToken"] = _waiterToken });
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "silence": return await BeatAsync(TimeSpan.FromMinutes(45), active: false) ?? Reply.Done();
            case "quarterHour": return await BeatAsync(TimeSpan.FromMinutes(16), active: false) ?? Reply.Done();
            case "commandWorks":
                await WaiterGoesAsync();
                return await BeatAsync(Beat, active: true) ?? Reply.Done();
            case "runStarts":
                await WaiterGoesAsync();
                (_run, _runAt) = (true, _time.GetUtcNow().ToUnixTimeMilliseconds());
                return await BeatAsync(Beat, active: true) ?? Reply.Done();
            case "runEnds":
                _run = false;
                return await BeatAsync(Beat, active: false) ?? Reply.Done();
            case "agentWaits":
            {
                var frame = await Rpc.CallAsync(_handler, _waiterPeer, "fleet.lease", new JsonObject { ["target"] = Resource, ["callerToken"] = _waiterToken });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _waiting = frame.GetProperty("result").GetProperty("lease").GetProperty("id").GetString();
                return await BeatAsync(Beat, active: false) ?? Reply.Done();
            }
            case "replyFinishing" or "replyNeedsUser":
            {
                var frame = await Rpc.CallAsync(_handler, _holderPeer, "fleet.overuseReply", new JsonObject
                {
                    ["incident"] = Mark?.Incident ?? _lastIncident ?? "sl-000000000000",
                    ["action"] = r.Action == "replyFinishing" ? "finishing" : "needs-user",
                    ["callerToken"] = _holderToken,
                });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                await _check.TickAsync(CancellationToken.None);
                return Reply.Done();
            }
            case "userLeavesIt":
                if (_open.LastOrDefault() is not { } q) return Reply.Fault("no question is up");
                return _check.TryAnswer(q.OwnerProcessId, q.Id, FleetStuckLeases.LeaveChoice) ? Reply.Done() : Reply.Fault("the answer was not taken");
            case "leaseEnds":
            {
                var frame = await Rpc.CallAsync(_handler, _holderPeer, "fleet.release", new JsonObject { ["leaseId"] = _lease, ["callerToken"] = _holderToken });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _run = false;
                await _check.TickAsync(CancellationToken.None);
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private FleetAllocationWire? Row => _check.Annotate(Snapshot()).Allocations.FirstOrDefault(a => a.Id == _lease);
    private FleetStuckWire? Mark => Row?.Stuck;

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var row = Row;
        var mark = row?.Stuck;
        if (mark is not null) _lastIncident = mark.Incident;
        var state = row is null ? "Released" : mark?.Stage switch
        {
            null => _run ? "WaitingOnRun" : "Working",
            "told" => mark.Waiting is null ? "Stuck" : "StuckWanted",
            "replied" => "Answered",
            "asked" => "Asked",
            "left" => "Left",
            var s => $"Other({s})",
        };
        if (mark is not null && _notes.Count(n => n.Contains(mark.Incident, StringComparison.Ordinal)) != 1) state += "(not one note)";
        if (_open.Count != (state == "Asked" ? 1 : 0)) state += $"({_open.Count} question(s) up)";
        return Task.FromResult(Reply.Ok(state, new()
        {
            ["run"] = _run ? "active" : "none",
            ["escalated"] = mark is { Stage: "asked" } ? mark.Escalated ?? "" : "",
        }));
    }

    private FleetSnapshotWire Snapshot()
    {
        var at = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var rows = _alloc.Leases().Select(l => new FleetAllocationWire(l.Id, l.Resource ?? l.Target, null, "e2e", l.State, null, null, [], null, null, null,
            new FleetOwnerWire(l.Holder.Host, l.Holder.ProcessId, l.Holder.Name), null, null, null, null, null, null, null, null, false, false, false, "lease")).ToList();
        if (_run)
            rows.Add(new FleetAllocationWire("r1", "runner-b", "default", "test", "running", "suite", "dotnet", [], null, null, null,
                new FleetOwnerWire("local", _holder, "holder"), 4, 4096, null, null, null, _runAt, _runAt, null, false, false, false, "tman", TmanId: "r1", CurrentCores: 3));
        return new FleetSnapshotWire(1, at, "statewalk", [], [], rows, []);
    }

    private sealed class NoTransport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => false;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("false", tmanArgs);
    }

    private sealed class Host(StuckLeaseDriver d) : IFleetStuckLeasesHost
    {
        public FleetSnapshotWire Snapshot() => d.Snapshot();
        public IReadOnlyList<FleetLeaseView> Leases() => d._alloc.Leases();
        public double? BackgroundCores(FleetSnapshotWire snap, string machine) => 0.1;
        public bool IsHere(string processId) => processId == d._holder;
        public Task<bool> TellAsync(FleetHolder holder, string text, CancellationToken ct) { d._notes.Add(text); return Task.FromResult(true); }
        public bool Ask(OveruseQuestion question) { d._open.Add(question); return true; }
        public void Withdraw(string ownerProcessId, string questionId) => d._open.RemoveAll(q => q.Id == questionId);
        public void Changed() { }
    }
}
