using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/reservation-forward-race.kdl over two daemons' real fleet handlers: t1's, which forwards, and hub's, which owns the
/// reservations. The driver is the window between them: it passes a <c>fleet.reserve</c> on when the scenario grants, and a
/// <c>fleet.unreserve</c> at once.
///
/// Bindings: fail* = the window's connection ends, after a second one is there (it carries what is given back); late = that
/// second one brings the first one's answer. Whatever a step makes t1's daemon give back has reached hub before the step ends.
/// </summary>
sealed class ReservationForwardDriver : IScenarioDriver
{
    public const string Fixture = "a-terminal-that-reserves-on-hub";
    private const string HostOfT1 = "ssh://box";

    private readonly HashSet<string> _live = [];
    private readonly string _pid = "sw-t1-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly HoldBox _hubBox = new("hub"), _herebox = new("box", aggregates: false);
    private readonly DesktopChangeFeed _feed = new();
    private readonly FleetRpcHandler _here, _hub;
    private readonly Peer _hubWindow = new();
    private Peer _window;
    private Flight? _flight;
    private volatile string? _forwardId;
    private JsonObject? _asked;
    private JsonNode? _granted;
    private bool _notified, _late, _grantedLate;

    public ReservationForwardDriver()
    {
        _live.Add(_pid);
        _token = ProcessTokens.Issue(_pid);
        _here = new FleetRpcHandler(null, null, _feed, pid => { lock (_live) return _live.Contains(pid); }, _ => "t1", allocations: _herebox.Allocations);
        _hub = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), _ => false, _ => null, allocations: _hubBox.Allocations);
        _hubWindow.Client.TryDeclareWindow();
        _window = Attach();
    }

    private Peer Attach()
    {
        var window = new Peer();
        window.Client.TryDeclareWindow();
        _feed.Subscribe(window.Client.Id, window: true, line => { OnNotified(window, line); return Task.CompletedTask; });
        return window;
    }

    private void OnNotified(Peer window, string line)
    {
        var frame = JsonNode.Parse(line)!;
        if (frame["method"]?.GetValue<string>() != "fleet.forwardRequested") return;
        var p = frame["params"]!;
        var id = p["forwardId"]!.GetValue<string>();
        var args = p["params"]!.DeepClone().AsObject();
        args["onBehalfOf"] = new JsonObject { ["host"] = HostOfT1, ["processId"] = p["processId"]!.GetValue<string>() };
        if (p["method"]!.GetValue<string>() == "fleet.reserve") { _asked = args; _forwardId = id; return; }
        _ = Task.Run(async () =>
        {
            var reply = await Rpc.CallAsync(_hub, _hubWindow, "fleet.unreserve", args);
            await AnswerAsync(window, id, reply.TryGetProperty("result", out var r) ? JsonNode.Parse(r.GetRawText()) : null);
        });
    }

    private Task<JsonElement> AnswerAsync(Peer window, string id, JsonNode? result) => Rpc.CallAsync(_here, window, "fleet.forwardResult",
        new JsonObject { ["forwardId"] = id, ["ok"] = result is not null, ["result"] = result?.DeepClone(), ["reason"] = result is null ? "not-found" : null });

    public async Task<Reply?> StartAsync()
    {
        await _hubBox.PollAsync();
        await _herebox.PollAsync();
        return null;
    }

    public void Dispose()
    {
        _here.Dispose();
        _hub.Dispose();
        ProcessTokens.Revoke(_pid);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "send":
                _flight = Flight.Send("q1", _here, new Peer(), "fleet.reserve",
                    new JsonObject { ["machine"] = "hub", ["kind"] = "build", ["callerToken"] = _token });
                return await Waits.UntilAsync(() => _forwardId is not null || _flight.Reply.IsCompleted) && _forwardId is not null
                    ? Reply.Done() : Reply.Fault($"no window was asked ({_flight.Outcome})");
            case "grant" or "grantLate":
                var granted = await Rpc.CallAsync(_hub, _hubWindow, "fleet.reserve", _asked!);
                if (Rpc.Refusal(granted) is { } refused) return refused;
                _granted = JsonNode.Parse(granted.GetProperty("result").GetRawText());
                _grantedLate = r.Action == "grantLate";
                return Reply.Done();
            case "answer" or "answerGone":
                await AnswerAsync(_window, _forwardId!, _granted);
                return await EndedAsync();
            case "fail" or "failGone":
                var closing = _window;
                _window = Attach();
                _feed.Unsubscribe(closing.Client.Id);
                _here.CleanupClient(closing.Client.Id);
                return await EndedAsync();
            case "late":
                await AnswerAsync(_window, _forwardId!, _granted);
                _late = true;
                await _here.GivenBack.WaitAsync(TimeSpan.FromSeconds(20));
                return Reply.Done();
            case "leave":
                lock (_live) _live.Remove(_pid);
                return Reply.Done();
            case "notified":
                ProcessTokens.Revoke(_pid);
                _notified = true;
                _here.OnProcessGone(_pid);
                await _here.GivenBack.WaitAsync(TimeSpan.FromSeconds(20));
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> EndedAsync()
    {
        if (!await Waits.UntilAsync(() => _flight!.Reply.IsCompleted)) return Reply.Fault("q1 was not answered");
        await _here.GivenBack.WaitAsync(TimeSpan.FromSeconds(20));
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        bool live;
        lock (_live) live = _live.Contains(_pid);
        return Task.FromResult(machine switch
        {
            "Terminal" => Reply.Ok(live ? "Live" : _notified ? "Gone" : "Leaving"),
            "Reservation" => Reply.Ok(_hubBox.State switch { null => "Absent", "Held" when _grantedLate => "HeldLate", var s => s }),
            "Request" => Reply.Ok(_flight is null ? "Unsent" : _flight.Outcome switch
            {
                null => "Sent",
                "" => "Answered",
                "window-gone" => _late ? "Late" : "Failed",
                var o => $"Answered({o})",
            }),
            _ => Reply.Fault($"no machine {machine}"),
        });
    }
}
