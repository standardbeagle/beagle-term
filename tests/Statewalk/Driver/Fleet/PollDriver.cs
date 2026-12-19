using System.Globalization;
using System.Text.Json;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/machine-poll-race.kdl against the daemon's poller of its own machine and its holds: a FleetAllocations (as the
/// daemon builds it, polling switched off so the driver runs every poll) over a fake tman that the poller calls through
/// its own seam (FleetMachinePoller.Run). Its <c>tman queue --json</c> parks the calling poll twice — before it prints
/// (<c>poll.started</c>) and after (<c>poll.printed</c>) — and prints the queue as tman has it at that moment. h1 is an
/// agent slot the spawn gate took with tman hold --wait (FleetAllocations.AdmitAgentAsync), waiting in the agents queue;
/// tman admits it when its hold process exits 0.
///
/// Bindings: start* = start the poll as its actor and wait for it to park before printing; print* = let it print; land*
/// = let it run to its end (its picture is Last, or was dropped); admit = h1's tman hold exits 0 (tman then lists it
/// admitted); tenSeconds = the test clock moves 11 s. Observed: which poll's report the poller's Last is and whether it
/// lists h1 admitted, each poll's place, and h1's state.
/// </summary>
sealed class PollDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-hold-waiting";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-17T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly SeamControl _seams = new();
    private readonly Launcher _launcher = new();
    private readonly FleetAllocations _alloc;
    private readonly FleetMachinePoller _poller;
    private FleetHold? _h1;
    private Task<FleetAllocations.GateOutcome>? _gate;
    private volatile bool _admitted;
    private string? _first;
    private readonly Dictionary<string, Task<MachinePoll>> _polls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MachinePoll> _landed = new(StringComparer.Ordinal);

    private const string Help = "usage: tman hold [--json] [--wait] [--running]";

    public PollDriver()
    {
        _alloc = new FleetAllocations(aggregates: true, inventoryPath: null, _launcher, transportOf: s => new LocalTransport(s.Name),
            time: _time, startPolling: false, localName: "runner-a");
        _poller = _alloc.Poller(_alloc.LocalMachine)!;
        _poller.Run = RunAsync;
        _alloc.Holds.RunTman = (_, _, _, _) => Task.FromResult(new TmanResult(0, "", "", false, false));
        foreach (var p in new[] { "pA", "pB" }) _seams.Arm(p, "poll.started", "poll.printed");
    }

    public async Task<Reply?> StartAsync()
    {
        await _poller.PollOnceAsync(CancellationToken.None);   // the fixture's own poll: capabilities, and the picture "Old"
        _gate = _alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None);
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while ((_h1 = _alloc.Holds.List().FirstOrDefault()) is null && DateTime.UtcNow < until) await Task.Delay(5);
        return _h1 is { Detached: true } ? null : Reply.Fault("the agent slot was not taken as a detached tman hold --wait");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _alloc.Dispose();
    }

    private async Task<TmanResult> RunAsync(ITmanTransport transport, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        switch (args[0])
        {
            case "queue":
                _seams.Reach("poll.started");
                var printed = Queue();
                if (SeamControl.Actor is { } actor) lock (_landed) _printedNew[actor] = _admitted;
                _seams.Reach("poll.printed");
                return new TmanResult(0, printed, "", false, false);
            case "ls":
                return new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false);
            default:
                await Task.CompletedTask;
                return new TmanResult(0, Help, "", false, false);
        }
    }

    /// <summary>The agents queue as tman has it now: h1 admitted once it is, else waiting.</summary>
    private string Queue()
    {
        var label = _h1?.Label;
        Dictionary<string, object?> Entry(string id, string state, string? bthold) => new()
        {
            ["id"] = id, ["state"] = state, ["hold"] = true, ["slots"] = 1, ["position"] = state == "queued" ? 1 : null,
            ["labels"] = bthold is null ? new Dictionary<string, string> { ["kind"] = "agent" }
                : new Dictionary<string, string> { ["kind"] = "agent", ["bthold"] = bthold },
        };
        var admitted = new List<object> { Entry("th-busy", "admitted", null) };
        var waiting = new List<object>();
        if (label is not null) (_admitted ? admitted : waiting).Add(Entry("th-h1", _admitted ? "admitted" : "queued", label));
        return JsonSerializer.Serialize(new
        {
            schema = 2,
            queues = new object[]
            {
                new
                {
                    name = "agents",
                    budget = new { cores = 8, memMb = 8192, slots = 4 },
                    booked = new { cores = 0, memMb = 0, slots = admitted.Count },
                    free = new { cores = 8, memMb = 8192, slots = 4 - admitted.Count },
                    admitted, waiting,
                },
            },
        });
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var poll = r.Instance!;
        switch (r.Action)
        {
            case var a when a!.StartsWith("start", StringComparison.Ordinal):
            {
                if (_polls.ContainsKey(poll)) return Reply.Unsupported($"{poll} is one poll");
                _first ??= poll;
                var task = Task.Run(async () =>
                {
                    SeamControl.Actor = poll;
                    var result = await _poller.PollOnceAsync(CancellationToken.None);
                    // The other poll is parked: whether this one is Last now is whether it was applied.
                    lock (_landed) { _landed[poll] = result; _applied[poll] = ReferenceEquals(_poller.Last, result); }
                    return result;
                });
                _polls[poll] = task;
                return await _seams.UntilParkedAsync(poll, "poll.started") ? Reply.Done() : Reply.Fault($"{poll} did not reach tman");
            }
            case var a when a!.StartsWith("print", StringComparison.Ordinal):
                if (!_seams.Go(poll)) return Reply.Fault($"{poll} was not parked");
                return await _seams.UntilParkedAsync(poll, "poll.printed") ? Reply.Done() : Reply.Fault($"{poll} did not print");
            case var a when a!.StartsWith("land", StringComparison.Ordinal):
                if (!_seams.Go(poll)) return Reply.Fault($"{poll} was not parked");
                try { await _polls[poll].WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (TimeoutException) { return Reply.Fault($"{poll} did not land"); }
                return Reply.Done();
            case "admit":
                _admitted = true;
                _launcher.Last!.Exit.TrySetResult(0);
                try { await _gate!.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (TimeoutException) { return Reply.Fault("the gate did not open on the admission"); }
                return Reply.Done();
            case "tenSeconds":
                _time.Advance(TimeSpan.FromSeconds(11));
                await Task.Delay(20);   // the gate's reporter, if any, runs on the clock
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var last = _poller.Last;
        string? by = null;
        lock (_landed) foreach (var (p, result) in _landed) if (ReferenceEquals(result, last)) by = p;
        var lists = last.Queue?.Queues.SelectMany(q => q.Entries).Any(e => e.State is not ("waiting" or "exited") && e.Labels.GetValueOrDefault("bthold") == _h1?.Label) ?? false;
        return Task.FromResult(machine switch
        {
            "Tman" => Reply.Ok(_admitted ? "With" : "Without"),
            "Hold" => Reply.Ok(_h1 is null ? "None" : _h1.State switch
            {
                "waiting" => "Waiting",
                "held" => _time.GetUtcNow() - (_h1.AdmittedAt ?? _time.GetUtcNow()) > TimeSpan.FromSeconds(10) ? "HeldLong" : "Held",
                "ended" => _h1.EndedWhy == "tman-ended" ? "Ended" : $"Ended({_h1.EndedWhy})",
                var s => $"Other({s})",
            }),
            "Order" => Reply.Ok(_first switch { null => "None", "pA" => "AFirst", _ => "BFirst" }),
            "Picture" => Reply.Ok(lists ? "New" : "Old"),
            "LastBy" => Reply.Ok(by switch { null => "Neither", "pA" => "A", _ => "B" }),
            "PollA" or "PollB" => Reply.Ok(PollState(instance, last)),
            _ => Reply.Fault($"no machine {machine}"),
        });
    }

    private string PollState(string poll, MachinePoll last)
    {
        if (!_polls.TryGetValue(poll, out var task)) return "Idle";
        lock (_landed)
        {
            switch (_seams.ParkedAt(poll))
            {
                case "poll.started": return "Started";
                case "poll.printed": return _printedNew.GetValueOrDefault(poll) ? "PrintedNew" : "PrintedOld";
            }
            if (!task.IsCompleted) return "Running";
            return _applied.GetValueOrDefault(poll) ? "Applied" : "Dropped";
        }
    }

    private readonly Dictionary<string, bool> _printedNew = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _applied = new(StringComparer.Ordinal);

    // ---- the fakes ------------------------------------------------------------------------------------

    private sealed class LocalTransport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => false;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("tman", tmanArgs);
    }

    private sealed class Launcher : IHoldLauncher
    {
        public Proc? Last { get; private set; }

        public IHoldProcess? Start(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, Action<string> onLine) =>
            Last = new Proc();
    }

    private sealed class Proc : IHoldProcess
    {
        public TaskCompletionSource<int> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int> Exited => Exit.Task;
        public void Stop() => Exit.TrySetResult(143);
        public void Dispose() { }
    }
}
