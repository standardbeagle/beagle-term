using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/lease.kdl against the lease table's owner: a FleetRpcHandler over a FleetLeaseTable with one
/// resource, runner-a (kind e2e, capacity 1), its resource and lease files in a temp directory, on a test
/// clock. Every terminal is a process id with a token minted for it (ProcessTokens, as the daemon mints one
/// per terminal), so each request proves its caller exactly as <c>beaglectl fleet</c> run in that terminal
/// does.
///
/// Bindings (docs/features/fleet-leases.md, "Wire"):
///   lease / leaseWaits         fleet.lease {target: runner-a, callerToken: the instance's own terminal}
///   renew                      fleet.renew {leaseId, callerToken}
///   release*                   fleet.release {leaseId, callerToken}
///   releaseByUser*             fleet.release {leaseId, force: user, window: true}, no token: the window
///   holderExits (environment)  the holder's terminal goes: its token is revoked and the handler is told
///                              (FleetRpcHandler.OnProcessGone, what ProcessRpcHandler.ProcessGone calls)
///   lapse (clock)              the test clock moves on 2 min 15 s; the handler's 15 s sweep fires on it
/// Actors: owner is the lease's own terminal (l1's or l2's); stranger is a third terminal holding nothing;
/// user is the window. Observed: fleet.status from the window (runner-a's held list; the lease's state)
/// and, once a lease has left fleet.status, the fleet.released event's why.
/// </summary>
sealed class LeaseDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-e2e";
    private const string Resource = "runner-a";

    private readonly string _dir;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-16T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly HashSet<string> _live = [];
    private readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private readonly FleetRpcHandler _handler;
    private readonly Peer _window = new();
    private readonly Dictionary<string, Peer> _terminals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _leaseOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _endedWhy = new(StringComparer.Ordinal);

    public LeaseDriver(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        var file = new FleetResourceFile(Path.Combine(dir, "fleet-resources.json"));
        var table = new FleetLeaseTable(_time, [new FleetResource(Resource, "e2e", 1)]);
        var bus = new EventBus(_time) { Sink = Remember };
        _handler = new FleetRpcHandler(table, file, new DesktopChangeFeed(), _live.Contains, pid => "terminal " + pid, _time) { Bus = bus };
        foreach (var t in new[] { "l1", "l2", "stranger" }) Terminal(t);
    }

    /// <summary>A live terminal of the daemon, with its token and its own connection.</summary>
    private void Terminal(string name)
    {
        var pid = "sw-" + name + "-" + Guid.NewGuid().ToString("N")[..8];
        _live.Add(pid);
        _tokens[name] = ProcessTokens.Issue(pid);
        _terminals[name] = new Peer();
    }

    private string PidOf(string name) => ProcessTokens.ProcessOf(_tokens[name]) ?? throw new InvalidOperationException($"{name}'s token was revoked");

    private void Remember(BeagleEvent e)
    {
        if (e.Type != EventTypes.FleetReleased) return;
        var data = JsonSerializer.SerializeToElement(e.Data);
        if (data.TryGetProperty("leaseId", out var id) && data.TryGetProperty("why", out var why))
            lock (_endedWhy) _endedWhy[id.GetString()!] = why.GetString() ?? "";
    }

    public void Dispose()
    {
        _handler.Dispose();
        foreach (var pid in _live) ProcessTokens.Revoke(pid);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The connection and token an actor speaks with for an instance: its owner, the stranger, or the window.</summary>
    private (Peer Peer, JsonObject Args) As(string? role, string instance)
    {
        switch (role)
        {
            case "user": return (_window, new JsonObject { ["window"] = true });
            case "stranger": return (_terminals["stranger"], new JsonObject { ["callerToken"] = _tokens["stranger"] });
            default: return (_terminals[instance], new JsonObject { ["callerToken"] = _tokens[instance] });
        }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var action = r.Action!;
        var inst = r.Instance!;
        switch (action)
        {
            case "lease" or "leaseWaits":
            {
                if (_leaseOf.ContainsKey(inst)) return Reply.Unsupported($"{inst} is one lease and was asked for; another is another lease");
                var (peer, args) = As(r.Role, inst);
                args["target"] = Resource;
                args["reason"] = "statewalk " + inst;
                var frame = await Rpc.CallAsync(_handler, peer, "fleet.lease", args);
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _leaseOf[inst] = frame.GetProperty("result").GetProperty("lease").GetProperty("id").GetString()!;
                return Reply.Done();
            }
            case "renew":
            case var a when a.StartsWith("release", StringComparison.Ordinal):
            {
                if (!_leaseOf.TryGetValue(inst, out var id)) return Reply.Fault($"{inst} was never asked for");
                var (peer, args) = As(r.Role, inst);
                args["leaseId"] = id;
                if (action.StartsWith("releaseByUser", StringComparison.Ordinal)) args["force"] = "user";
                var frame = await Rpc.CallAsync(_handler, peer, action == "renew" ? "fleet.renew" : "fleet.release", args);
                return Rpc.Refusal(frame) ?? Reply.Done();
            }
            case var a when a.StartsWith("holderExits", StringComparison.Ordinal):
            {
                var pid = PidOf(inst);
                _live.Remove(pid);
                ProcessTokens.Revoke(pid);
                _handler.OnProcessGone(pid);
                return Reply.Done();
            }
            case "lapse":
                _time.Advance(TimeSpan.FromSeconds(135));
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var frame = await Rpc.CallAsync(_handler, _window, "fleet.status", new JsonObject { ["window"] = true });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"fleet.status refused: {refused.Code}");
        var status = frame.GetProperty("result");
        if (machine == "Box")
        {
            var box = status.GetProperty("resources").EnumerateArray().FirstOrDefault(x => x.GetProperty("name").GetString() == Resource);
            if (box.ValueKind == JsonValueKind.Undefined) return Reply.Ok("Missing");
            return Reply.Ok("Listed", new() { ["held"] = box.GetProperty("held").GetArrayLength() });
        }
        if (!_leaseOf.TryGetValue(instance, out var id)) return Reply.Ok("Absent");
        var lease = status.GetProperty("leases").EnumerateArray().FirstOrDefault(l => l.GetProperty("id").GetString() == id);
        if (lease.ValueKind != JsonValueKind.Undefined)
            return Reply.Ok(lease.GetProperty("state").GetString() switch
            {
                "held" when lease.GetProperty("resource").GetString() == Resource => "Held",
                "queued" => "Queued",
                var s => $"Other({s})",
            });
        string? why;
        lock (_endedWhy) why = _endedWhy.GetValueOrDefault(id);
        return Reply.Ok(why switch
        {
            "released" => "Released",
            "released-by-user" => "ReleasedByUser",
            "holder-exited" => "HolderGone",
            "expired" => "Expired",
            null => "Gone(no fleet.released event)",
            _ => $"Gone({why})",
        });
    }
}
