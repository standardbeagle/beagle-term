using System.Globalization;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/lease-takeover-race.kdl: a hub daemon taking its lease table back, raced by the requests that waited for
/// it. The hub is a FleetHome built from an inventory that names this machine the hub by address, the address check
/// handed to the driver (FleetHome.FromInventory's <c>background</c>), so "the decision is made" is a step; the
/// take-over (FleetRpcHandler.TakeOwnership, run on the decision) parks at <c>fleet.own.beforeRestore</c>; each request
/// parks at <c>fleet.route.owned</c>, the moment it is past the owner's gate. fleet-leases.json holds l1: runner-a,
/// held by terminal t1 before the restart.
///
/// Bindings: decide = run the address check (and wait for the take-over to park); restore = let it go (and wait for
/// l1 to be back, then for every waiting request to reach the table); renewSent* = t1's fleet.renew {leaseId: l1};
/// askSent* = t2's fleet.lease {target: runner-a}; renewActs/renewMisses, askQueues/askTakes = let the request go and
/// wait for its answer. Observed: the parked points, the requests' answers, and the table.
/// </summary>
sealed class TakeoverDriver : IScenarioDriver
{
    public const string Fixture = "hub-restarting-holding-l1";
    private const string Resource = "runner-a";
    private const string L1 = "lease-l1000000000";
    private const string OwnerActor = "owner";

    private readonly string _dir;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-17T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly SeamControl _seams = new();
    private readonly HashSet<string> _live = [];
    private readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private readonly FleetLeaseTable _table;
    private readonly FleetHome _home;
    private readonly FleetRpcHandler _handler;
    private Action? _decide;
    private readonly Dictionary<string, Flight> _flights = new(StringComparer.Ordinal);

    public TakeoverDriver(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        foreach (var t in new[] { "t1", "t2" })
        {
            var pid = "sw-" + t + "-" + Guid.NewGuid().ToString("N")[..8];
            _live.Add(pid);
            _tokens[t] = ProcessTokens.Issue(pid);
        }
        var inventory = Path.Combine(dir, "machines.kdl");
        File.WriteAllText(inventory, $$"""
            machine "hub-box" { ssh "hub-box"; role "hub" }
            machine "{{Resource}}" { ssh "{{Resource}}"; role "e2e"; kind "e2e" }
            """);
        _home = FleetHome.FromInventory(localMode: false, inventory, isMe: ssh => ssh == "hub-box",
            background: decide => { _decide = decide; return Task.CompletedTask; });

        var resources = new FleetResourceFile(Path.Combine(dir, "fleet-resources.json"));
        var now = _time.GetUtcNow();
        new FleetLeaseFile(Path.Combine(dir, "fleet-leases.json")).Save([
            new FleetLeaseRecord(L1, FleetHolder.LocalHost, PidOf("t1"), "t1", Resource, "statewalk l1", "held", Resource,
                now - TimeSpan.FromMinutes(10), now - TimeSpan.FromMinutes(10), now - TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(2)),
        ]);
        _table = new FleetLeaseTable(_time, [new FleetResource(Resource, "e2e", 1)]);
        _seams.Arm(OwnerActor, "fleet.own.beforeRestore");
        // The take-over runs as a continuation of the decision, in the execution context this constructor runs in.
        SeamControl.Actor = OwnerActor;
        try
        {
            _handler = new FleetRpcHandler(_table, resources, new DesktopChangeFeed(), _live.Contains, pid => "terminal " + pid, _time, home: _home);
        }
        finally { SeamControl.Actor = null; }
    }

    private string PidOf(string t) => ProcessTokens.ProcessOf(_tokens[t])!;

    public void Dispose()
    {
        _seams.Dispose();
        _handler.Dispose();
        foreach (var t in _tokens.Values) if (ProcessTokens.ProcessOf(t) is { } pid) ProcessTokens.Revoke(pid);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "decide":
                if (_decide is not { } decide) return Reply.Fault("the hub's address check was not handed over");
                decide();
                return await _seams.UntilParkedAsync(OwnerActor, "fleet.own.beforeRestore")
                    ? Reply.Done() : Reply.Fault("the take-over did not reach its restore");
            case "restore":
            {
                if (!_seams.Go(OwnerActor)) return Reply.Fault("the take-over was not parked");
                var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (_table.Get(L1) is null && DateTime.UtcNow < until) await Task.Delay(5);
                // Every request that waited for the gate goes through it to the table (or answers).
                foreach (var f in _flights.Values) await _seams.ParkedOrEndedAsync(f.Actor, f.Reply);
                return Reply.Done();
            }
            case "renewSentEarly" or "renewSentLate":
                return await SendAsync("r1", "t1", "fleet.renew", new JsonObject { ["leaseId"] = L1 }, waitsAtGate: r.Action == "renewSentEarly");
            case "askSentEarly" or "askSentLate":
                return await SendAsync("n1", "t2", "fleet.lease", new JsonObject { ["target"] = Resource, ["reason"] = "statewalk n1" },
                    waitsAtGate: r.Action == "askSentEarly");
            case "renewActs" or "renewMisses":
                return await AnswerAsync("r1");
            case "askQueues" or "askTakes":
                return await AnswerAsync("n1");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> SendAsync(string actor, string terminal, string method, JsonObject args, bool waitsAtGate)
    {
        if (_flights.ContainsKey(actor)) return Reply.Unsupported($"{actor} is one request and was sent");
        args["callerToken"] = _tokens[terminal];
        _seams.Arm(actor, "fleet.route.owned");
        var f = Flight.Send(actor, _handler, new Peer(), method, args);
        _flights[actor] = f;
        if (waitsAtGate) await _seams.SettleAsync(actor, f.Reply);
        else await _seams.ParkedOrEndedAsync(actor, f.Reply);
        return Reply.Done();
    }

    private async Task<Reply> AnswerAsync(string actor)
    {
        if (!_flights.TryGetValue(actor, out var f)) return Reply.Fault($"{actor} was never sent");
        _seams.Go(actor);
        try { await f.Reply.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (TimeoutException) { return Reply.Fault($"{actor} was not answered"); }
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Owner" => Reply.Ok(_seams.ParkedAt(OwnerActor) is not null ? "Taking"
            : !_home.Decided.IsCompleted ? "Deciding"
            : _table.Get(L1) is not null ? "Owner" : "Taking"),
        "Lease" => Reply.Ok(_table.Get(L1) is { State: "held" } ? "Held" : _table.Get(L1) is null ? "OnFile" : "Other(" + _table.Get(L1)!.State + ")"),
        "Renew" => Reply.Ok(RequestState("r1", f => f.Outcome switch
        {
            "" when f.Result?.GetProperty("lease").GetProperty("state").GetString() == "held" => "Renewed",
            "not-found" => "Lost",
            var o => $"Answered({o})",
        })),
        "Ask" => Reply.Ok(RequestState("n1", f => f.Outcome switch
        {
            "" => f.Result?.GetProperty("lease").GetProperty("state").GetString() switch
            {
                "queued" => "Queued",
                "held" => "Took",
                var s => $"Answered({s})",
            },
            var o => $"Answered({o})",
        })),
        _ => Reply.Fault($"no machine {machine}"),
    });

    private string RequestState(string actor, Func<Flight, string> answered)
    {
        if (!_flights.TryGetValue(actor, out var f)) return "Unsent";
        if (_seams.ParkedAt(actor) == "fleet.route.owned") return "AtTable";
        return f.Reply.IsCompleted ? answered(f) : "Waiting";
    }
}
