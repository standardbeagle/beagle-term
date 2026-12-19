using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/lease-exit-race.kdl: terminal t1 asks for runner-a (free) while it exits. The request parks at
/// <c>fleet.lease.proven</c> (after HolderFor) and <c>fleet.lease.inserted</c> (after the table took it); t1's exit is
/// the daemon's two steps, driven apart: <c>leave</c> takes it out of the process index (what the handler's
/// liveness check reads), <c>notified</c> revokes its token and calls FleetRpcHandler.OnProcessGone, as
/// ProcessRpcHandler.RaiseProcessGone does after the index removal. Observed: the table (t1's lease), the
/// fleet.released event for it, and the request's answer.
/// </summary>
sealed class LeaseExitDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-free-t1";
    private const string Resource = "runner-a";
    private const string Actor = "q1";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-17T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly SeamControl _seams = new();
    private readonly HashSet<string> _live = [];
    private readonly string _pid = "sw-t1-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly FleetLeaseTable _table;
    private readonly FleetRpcHandler _handler;
    private readonly List<string> _released = [];
    private Flight? _flight;
    private bool _notified;

    public LeaseExitDriver()
    {
        _live.Add(_pid);
        _token = ProcessTokens.Issue(_pid);
        _table = new FleetLeaseTable(_time, [new FleetResource(Resource, "e2e", 1)]);
        var bus = new EventBus(_time) { Sink = Remember };
        _handler = new FleetRpcHandler(_table, null, new DesktopChangeFeed(), pid => { lock (_live) return _live.Contains(pid); },
            pid => "t1", _time) { Bus = bus };
        _seams.Arm(Actor, "fleet.lease.proven", "fleet.lease.inserted");
    }

    private void Remember(BeagleEvent e)
    {
        if (e.Type != EventTypes.FleetReleased) return;
        var data = JsonSerializer.SerializeToElement(e.Data);
        if (data.TryGetProperty("holderProcessId", out var p) && p.GetString() == _pid && data.TryGetProperty("why", out var why))
            lock (_released) _released.Add(why.GetString() ?? "");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _handler.Dispose();
        ProcessTokens.Revoke(_pid);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "send" or "sendRefused":
                if (_flight is not null) return Reply.Unsupported("q1 is one request and was sent");
                _flight = Flight.Send(Actor, _handler, new Peer(), "fleet.lease",
                    new JsonObject { ["target"] = Resource, ["reason"] = "statewalk q1", ["callerToken"] = _token });
                await _seams.SettleAsync(Actor, _flight.Reply);
                return Reply.Done();
            case "insert":
            case "answerHeld" or "answerWithdrawn":
                if (_flight is null) return Reply.Fault("q1 was never sent");
                if (!_seams.Go(Actor)) return Reply.Fault("q1 was not parked");
                await _seams.SettleAsync(Actor, _flight.Reply);
                if (r.Action != "insert")
                {
                    try { await _flight.Reply.WaitAsync(TimeSpan.FromSeconds(20)); }
                    catch (TimeoutException) { return Reply.Fault("q1 was not answered"); }
                }
                return Reply.Done();
            case "leave":
                lock (_live) _live.Remove(_pid);
                return Reply.Done();
            case "notified":
                ProcessTokens.Revoke(_pid);
                _notified = true;
                _handler.OnProcessGone(_pid);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        bool live;
        lock (_live) live = _live.Contains(_pid);
        return Task.FromResult(machine switch
        {
            "Terminal" => Reply.Ok(live ? "Live" : _notified ? "Gone" : "Leaving"),
            "Lease" => Reply.Ok(LeaseState()),
            "Request" => Reply.Ok(_flight is null ? "Unsent"
                : _seams.ParkedAt(Actor) switch
                {
                    "fleet.lease.proven" => "Proven",
                    "fleet.lease.inserted" => "Inserted",
                    _ when !_flight.Reply.IsCompleted => "InFlight",
                    _ => _flight.Outcome switch
                    {
                        "" => "Answered",
                        "no-identity" => _released.Count > 0 || _table.Leases().Any(l => l.Holder.ProcessId == _pid) ? "Withdrawn" : "Refused",
                        var o => $"Answered({o})",
                    },
                }),
            _ => Reply.Fault($"no machine {machine}"),
        });
    }

    private string LeaseState()
    {
        var held = _table.Leases().Where(l => l.Holder.ProcessId == _pid).ToList();
        if (held.Count == 1 && held[0].State == "held") return "Held";
        if (held.Count > 0) return $"Other({held.Count} {held[0].State})";
        lock (_released)
        {
            if (_released.Count == 1 && _released[0] == "holder-exited") return "Ended";
            if (_released.Count > 0) return $"Ended({string.Join(",", _released)})";
        }
        return _flight?.Outcome == "no-identity" ? "Never" : "Absent";
    }
}
