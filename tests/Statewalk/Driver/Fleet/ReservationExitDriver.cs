using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/reservation-exit-race.kdl: terminal t1 reserves room on this machine (<c>fleet.reserve</c>) while it exits. The request
/// parks at <c>fleet.reserve.proven</c> and <c>fleet.reserve.started</c>; the exit's two steps are driven apart, as
/// <see cref="LeaseExitDriver"/> does. Observed: FleetHolds, whether the fake <c>tman hold</c> was stopped, and the answer.
/// </summary>
sealed class ReservationExitDriver : IScenarioDriver
{
    public const string Fixture = "a-terminal-that-reserves-here";
    private const string Actor = "q1";

    private readonly SeamControl _seams = new();
    private readonly HashSet<string> _live = [];
    private readonly string _pid = "sw-t1-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly HoldBox _box = new("runner-a");
    private readonly FleetRpcHandler _handler;
    private Flight? _flight;
    private bool _notified;

    public ReservationExitDriver()
    {
        _live.Add(_pid);
        _token = ProcessTokens.Issue(_pid);
        _handler = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(),
            pid => { lock (_live) return _live.Contains(pid); }, _ => "t1", allocations: _box.Allocations);
        _seams.Arm(Actor, "fleet.reserve.proven", "fleet.reserve.started");
    }

    public async Task<Reply?> StartAsync()
    {
        await _box.PollAsync();
        return null;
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
                _flight = Flight.Send(Actor, _handler, new Peer(), "fleet.reserve", new JsonObject { ["kind"] = "build", ["callerToken"] = _token });
                await _seams.SettleAsync(Actor, _flight.Reply);
                return Reply.Done();
            case "start" or "answerHeld" or "answerWithdrawn":
                if (_flight is null) return Reply.Fault("q1 was never sent");
                if (!_seams.Go(Actor)) return Reply.Fault("q1 was not parked");
                await _seams.SettleAsync(Actor, _flight.Reply);
                if (r.Action != "start" && !await Waits.UntilAsync(() => _flight.Reply.IsCompleted)) return Reply.Fault("q1 was not answered");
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
            "Reservation" => Reply.Ok(_box.State ?? (_flight?.Outcome == "no-identity" ? "Never" : "Absent")),
            "Request" => Reply.Ok(_flight is null ? "Unsent"
                : _seams.ParkedAt(Actor) switch
                {
                    "fleet.reserve.proven" => "Proven",
                    "fleet.reserve.started" => "Started",
                    _ when !_flight.Reply.IsCompleted => "InFlight",
                    _ => _flight.Outcome switch
                    {
                        "" => "Answered",
                        "no-identity" => _box.State is null ? "Refused" : "Withdrawn",
                        var o => $"Answered({o})",
                    },
                }),
            _ => Reply.Fault($"no machine {machine}"),
        });
    }
}

/// <summary>A machine's allocations with a fake tman that queues every hold, and what became of the one reservation made on it.</summary>
sealed class HoldBox
{
    private readonly Launcher _launcher = new();
    public FleetAllocations Allocations { get; }

    public HoldBox(string name, bool aggregates = true)
    {
        Allocations = new FleetAllocations(aggregates, inventoryPath: null, _launcher, transportOf: s => new Transport(s.Name),
            startPolling: false, localName: name);
        Allocations.Poller(Allocations.LocalMachine)!.Run = (_, args, _, _) => Task.FromResult(new TmanResult(0, args[0] switch
        {
            "queue" => """
                {"schema":2,"queues":[{"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384}}]}
                """,
            "ls" => "{\"runs\":[],\"holds\":[]}",
            _ => "",
        }, "", false, false));
    }

    public Task PollAsync() => Allocations.Poller(Allocations.LocalMachine)!.PollOnceAsync(CancellationToken.None);

    /// <summary>Held, Ended, or null when none was made.</summary>
    public string? State
    {
        get
        {
            var made = _launcher.Made;
            if (made.Count == 0) return null;
            var listed = Allocations.Holds.List().Count;
            var running = made.Count(h => !h.Stopped);
            return (made.Count, listed, running) switch
            {
                (1, 1, 1) => "Held",
                (1, 0, 0) => "Ended",
                _ => $"Other(made {made.Count}, listed {listed}, running {running})",
            };
        }
    }

    private sealed class Transport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => false;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("tman", tmanArgs);
    }

    private sealed class Launcher : IHoldLauncher
    {
        private readonly List<Hold> _made = [];
        public IReadOnlyList<Hold> Made { get { lock (_made) return [.. _made]; } }

        public IHoldProcess? Start(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, Action<string> onLine)
        {
            var hold = new Hold();
            lock (_made) _made.Add(hold);
            return hold;
        }
    }

    private sealed class Hold : IHoldProcess
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Stopped;
        public Task<int> Exited => _exit.Task;
        public void Stop() { Stopped = true; _exit.TrySetResult(143); }
        public void Dispose() { }
    }
}
