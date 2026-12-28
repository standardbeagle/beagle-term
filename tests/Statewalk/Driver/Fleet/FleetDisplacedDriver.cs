using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/fleet-displaced.kdl against two real FleetRpcHandler objects on one fleet-leases.json, each with a table of its own, on one
/// test clock. runner-a and runner-b take one lease each; t1 holds runner-a in the first server from the start.
///
/// Bindings:
///   otherTakes              a second handler reads the file, as a server that binds the path does
///   notices…                FleetRpcHandler.GiveUp, as SessionServer.Endpoint.cs calls it
///   waits, asksA, takes…    fleet.lease in the server the terminal belongs to
///   isRefused               fleet.lease and fleet.addResource in the first server; anything but `displaced` is a fault
///   renews                  fleet.renew in the first server, then 90 s on the clock, over which both servers sweep
///   releases, exits         fleet.release, or the terminal's end, in the first server
///   sweeps…                 15 s on the clock
/// The terminals of the other server renew their own leases before the clock moves.
/// Observed: fleet.status of each server, the lease file as a reader of the driver's own finds it, and the notes on disk.
/// </summary>
sealed class FleetDisplacedDriver : IScenarioDriver
{
    public const string Fixture = "two-servers-one-lease-file";
    private const string A = "runner-a", B = "runner-b";

    private readonly string _dir;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-27T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly HashSet<string> _live = [];
    private readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _leases = new(StringComparer.Ordinal);
    private readonly FleetRpcHandler _old;
    private FleetRpcHandler? _other;
    private string _path = "Own";

    public FleetDisplacedDriver(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        foreach (var t in new[] { "l1", "q1", "x", "w" })
        {
            var pid = "sw-" + t + "-" + Guid.NewGuid().ToString("N")[..8];
            _live.Add(pid);
            _tokens[t] = ProcessTokens.Issue(pid);
        }
        _old = NewServer();
    }

    private FleetRpcHandler NewServer() => new(
        new FleetLeaseTable(_time, [new FleetResource(A, "e2e"), new FleetResource(B, "e2e")]),
        new FleetResourceFile(Path.Combine(_dir, "fleet-resources.json")), new DesktopChangeFeed(), _live.Contains, pid => "terminal " + pid, _time);

    public async Task<Reply?> StartAsync()
    {
        var asked = await AskAsync(_old, "l1", A);
        return asked.Code is null ? null : asked;
    }

    private Task<JsonElement> CallAsync(FleetRpcHandler server, string terminal, string method, JsonObject args)
    {
        args["callerToken"] = _tokens[terminal];
        return Rpc.CallAsync(server, new Peer(), method, args);
    }

    private async Task<Reply> AskAsync(FleetRpcHandler server, string terminal, string machine)
    {
        var frame = await CallAsync(server, terminal, "fleet.lease", new JsonObject { ["target"] = machine });
        if (Rpc.Refusal(frame) is { } refused) return refused;
        _leases[terminal] = frame.GetProperty("result").GetProperty("lease").GetProperty("id").GetString()!;
        return Reply.Done();
    }

    private async Task<Reply> PassAsync(TimeSpan time)
    {
        foreach (var t in new[] { "x", "w" })
            if (_leases.TryGetValue(t, out var id)
                && Rpc.Refusal(await CallAsync(_other!, t, "fleet.renew", new JsonObject { ["leaseId"] = id })) is { } refused) return refused;
        _time.Advance(time);
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "otherTakes":
                _other = NewServer();
                _path = "Taken";
                return Reply.Done();
            case "notices" or "noticesWithAWaiter":
                _old.GiveUp();
                _path = "Noticed";
                return Reply.Done();
            case "waits":
                return await AskAsync(_old, "q1", A);
            case "isRefused":
            {
                var lease = Rpc.Refusal(await CallAsync(_old, "q1", "fleet.lease", new JsonObject { ["target"] = B }));
                var add = Rpc.Refusal(await CallAsync(_old, "q1", "fleet.addResource", new JsonObject { ["name"] = "runner-c", ["kind"] = "e2e" }));
                return lease?.Code == "displaced" && add?.Code == "displaced" ? Reply.Done()
                    : Reply.Fault($"fleet.lease: {lease?.Code ?? "done"}, fleet.addResource: {add?.Code ?? "done"}");
            }
            case "renews":
                if (Rpc.Refusal(await CallAsync(_old, "l1", "fleet.renew", new JsonObject { ["leaseId"] = _leases["l1"] })) is { } refused) return refused;
                return await PassAsync(TimeSpan.FromSeconds(90));
            case "releases":
                return Rpc.Refusal(await CallAsync(_old, "l1", "fleet.release", new JsonObject { ["leaseId"] = _leases["l1"] })) ?? Reply.Done();
            case "exits":
            {
                var pid = ProcessTokens.ProcessOf(_tokens["l1"])!;
                _live.Remove(pid);
                ProcessTokens.Revoke(pid);
                _old.OnProcessGone(pid);
                return Reply.Done();
            }
            case "sweeps" or "sweepsTheEnd":
                return await PassAsync(FleetRpcHandler.SweepEvery);
            case "asksA" or "takesA":
                return await AskAsync(_other!, "x", A);
            case "takesB":
                return await AskAsync(_other!, "w", B);
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>A lease's state in one server's fleet.status; null when it is not listed.</summary>
    private async Task<string?> StateAsync(FleetRpcHandler server, string lease)
    {
        if (!_leases.TryGetValue(lease, out var id)) return null;
        var status = await Rpc.CallAsync(server, new Peer(), "fleet.status", new JsonObject { ["window"] = true });
        var found = status.GetProperty("result").GetProperty("leases").EnumerateArray().FirstOrDefault(l => l.GetProperty("id").GetString() == id);
        return found.ValueKind == JsonValueKind.Undefined ? null : found.GetProperty("state").GetString();
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Path": return Reply.Ok(_path);
            case "OldLease": return Reply.Ok(Named(await StateAsync(_old, "l1"), held: "Held", queued: "Queued"));
            case "OldWaiter": return Reply.Ok(!_leases.ContainsKey("q1") ? "Absent" : Named(await StateAsync(_old, "q1"), held: "Held", queued: "Waits"));
            case "OtherCopy": return Reply.Ok(_other is null ? "Absent" : Named(await StateAsync(_other, "l1"), held: "Held", queued: "Queued"));
            case "OtherAsk": return Reply.Ok(!_leases.ContainsKey("x") ? "Absent" : Named(await StateAsync(_other!, "x"), held: "Holds", queued: "Waits"));
            case "OtherGrant":
                return Reply.Ok(!_leases.TryGetValue("w", out var w) ? "Absent"
                    : new FleetLeaseFile(Path.Combine(_dir, "fleet-leases.json")).Load().Any(l => l.Id == w) ? "OnFile" : "Lost");
            case "Note":
            {
                var notes = Path.Combine(_dir, "fleet-leases.notes");
                return Reply.Ok(Directory.Exists(notes) && Directory.EnumerateFiles(notes).Any() ? "Written" : "None");
            }
        }
        return Reply.Fault($"no machine {machine}");
    }

    private static string Named(string? state, string held, string queued) =>
        state switch { null => "Ended", "held" => held, "queued" => queued, _ => $"Other({state})" };

    public void Dispose()
    {
        _old.Dispose();
        _other?.Dispose();
        foreach (var token in _tokens.Values) if (ProcessTokens.ProcessOf(token) is { } pid) ProcessTokens.Revoke(pid);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
