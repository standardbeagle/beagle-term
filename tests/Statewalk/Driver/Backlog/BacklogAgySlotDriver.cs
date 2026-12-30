using System.Text;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-slot-agy.kdl against a BacklogService with a running cap of one, wired as the daemon wires it to a
/// ProcessRpcHandler that holds the first item's agy terminal. The terminal prints what agy 1.6.4 prints (OSC 7501); the items
/// behind it start in fake terminals. Handler, terminal and service read one test clock.
/// It is kept ahead of the real clock, which stamps what the terminal prints: a report counts as printed past once output is a
/// second younger, so on a slow machine a clock that stands still makes agy's `idle` look overtaken.
///
/// Bindings, each followed by one service tick:
///   prompt, permit            state=working
///   finish / finishAsking     state=done with the first line of the answer
///   escape                    state=idle
///   askPermission             state=blocked:kind=permission
///   quarterPasses…            the test clock moves on fifteen minutes, in half minutes with a tick and BacklogService.CloseFinishedAsync after each; the terminal's
///                             processes use a whole core meanwhile
///   endsWhile…                the item behind ends (BacklogService.OnExited) and another one is queued
/// Observed: the item's slot (BacklogService.SlotOf), the reminders its agent had (counted at BacklogService.AskAgent), the state of the item behind it, and the count both give.
/// </summary>
sealed class BacklogAgySlotDriver : IScenarioDriver
{
    public const string Fixture = "backlog-one-slot-agy";

    private static readonly TimeSpan Ahead = TimeSpan.FromMinutes(1);
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow + Ahead);
    private readonly ProcessRpcHandler _processes;
    private readonly FeedPty _pty = new(pid: 1);
    private readonly ManagedProcess _term;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sw-backlog-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly BacklogService _backlog;
    private readonly HashSet<string> _others = [];
    private string _item = "", _next = "";
    private TimeSpan _cpu;
    private int _marker, _reminders;

    public BacklogAgySlotDriver()
    {
        Directory.CreateDirectory(_folder);
        _processes = new ProcessRpcHandler(new(), new()) { ActivityClock = _time, HostCpuOverride = _ => _cpu };
        var id = "sw-backlog-" + Guid.NewGuid().ToString("N")[..8];
        _term = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "agy", Name = "agy",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, _pty, onExited: null, hasScreen: true) { ProcessTable = () => [], StatusClock = _time };
        _term.AttachAndStartReading(null);
        _processes.SeedProcessForTest(_term);
        var main = new BacklogMain(_time);
        _backlog = new BacklogService(new BacklogStore(null), _time, maxRunning: 1)
        {
            NudgeOnChange = false,
            InstanceId = "statewalk",
            ProjectRoot = _ => _folder,
            IsLive = pid => _others.Contains(pid) || _processes.BacklogFactsOf(pid) is not null,
            FactsOf = _processes.BacklogFactsOf,
            Main = main, Branches = new BranchLedger(main, new BranchDrops(Path.Combine(_folder, "drops"), _time), _time),
            CloseFactsOf = _processes.CloseFactsOf, CloseTerminal = (_, _) => throw new InvalidOperationException("agy never says that it is finished"),
            AskAgent = (_, _, _) => { _reminders++; return Task.FromResult(true); },
        };
        _backlog.Start = (item, _, _, _) =>
        {
            if (item.Id == _item) return Task.FromResult(BacklogStartResult.Started(id));
            _others.Add("p-" + item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        };
    }

    private string Queue(string title) => _backlog.Add(new BacklogService.AddRequest("folder:/" + title, title, BacklogAgents.Agy,
        "do it", title, null, BacklogPriority.Normal, null, null, null)).Item!.Id;

    public async Task<Reply?> StartAsync()
    {
        if (await SayAsync("working") is { } fault) return fault;
        _item = Queue("first");
        await TickAsync();
        _next = Queue("behind");
        await TickAsync();
        return _backlog.Store.Get(_item)?.State == BacklogStates.Running ? null : Reply.Fault("the fixture's item did not start");
    }

    private Task TickAsync() => _backlog.TickAsync(CancellationToken.None);

    public void Dispose()
    {
        try { _term.Dispose(); } catch (Exception) { }
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(TimeSpan.FromMilliseconds(10));
        if (DateTimeOffset.UtcNow + Ahead is var least && least > _time.GetUtcNow()) _time.SetUtcNow(least);
        Reply? fault = null;
        switch (r.Action)
        {
            case "prompt":
                _term.WriteInput(Convert.ToBase64String("go on\r"u8), fromUser: true);
                fault = await SayAsync("working");
                _reminders = 0;
                break;
            case "permit": fault = await SayAsync("working"); break;
            case "finish": fault = await SayAsync("done", "Merged and deployed."); break;
            case "finishAsking": fault = await SayAsync("done", "Both versions work. Which one should I merge?"); break;
            case "escape": fault = await SayAsync("idle"); break;
            case "askPermission": fault = await SayAsync("blocked:kind=permission", "npm test"); break;
            case "quarterPassesFree" or "quarterPassesAsked" or "quarterPassesHeld":
                var step = TimeSpan.FromSeconds(30);
                for (var passed = TimeSpan.Zero; passed < TimeSpan.FromMinutes(15); passed += step)
                {
                    _time.Advance(step);
                    _cpu += step;
                    await TickAsync();
                    await _backlog.CloseFinishedAsync(CancellationToken.None);
                }
                break;
            case "endsWhileHeld" or "endsWhileFree":
                _others.Remove("p-" + _next);
                _backlog.OnExited("p-" + _next, 0);
                _next = Queue("behind");
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        if (fault is not null) return fault;
        await TickAsync();
        return Reply.Done();
    }

    /// <summary>agy prints its state, then a marker record; waits until both were read.</summary>
    private async Task<Reply?> SayAsync(string state, string? msg = null)
    {
        var marker = "zz-marker-" + ++_marker;
        var words = msg is null ? "" : ":msg=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(msg));
        _pty.Feed($"\u001b]7501;state={state}:app=antigravity{words}\u001b\\\u001b]7501;state=done:id={marker}\u001b\\");
        if (!await Waits.UntilAsync(() => _term.ProgramStatus.Any(v => v.Record.Id == marker)))
            return Reply.Fault($"the report '{state}' was never applied");
        _pty.Feed($"\u001b]7501;state=clear:id={marker}\u001b\\");
        return await Waits.UntilAsync(() => !_term.ProgramStatus.Any(v => v.Record.Id == marker))
            ? null : Reply.Fault("the marker record was never cleared");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Observe(machine));

    private Reply Observe(string machine)
    {
        var item = _backlog.Store.Get(_item);
        if (item is not { State: BacklogStates.Running } || _processes.BacklogFactsOf(_term.Model.Id) is not { } facts)
            return Reply.Fault("the agent's terminal was closed, or its item ended");
        var slot = _backlog.SlotOf(item);
        var held = slot is not { Free: true };
        var started = _backlog.Store.Get(_next)?.State == BacklogStates.Running;
        if (_backlog.RunningCount != (held ? 1 : 0) + (started ? 1 : 0))
            return Reply.Fault($"{_backlog.RunningCount} counted, held {held}, next started {started}");
        return machine switch
        {
            "Turn" => Reply.Ok(slot?.Kind switch
            {
                null => "Working",
                BacklogSlotKind.Unsure => facts.TurnEnded ? "Done" : "Stopped",
                _ => facts.Activity == "needs-input" ? "Blocked" : "Asked",
            }),
            "Word" => item.Silence?.Reminders is { } on && on != _reminders ? Reply.Fault($"{on} reminders on record, {_reminders} sent")
                : item.Silence is null ? _reminders == 0 ? Reply.Ok("None") : Reply.Fault("reminded, and not on record")
                : item.Silence is { Step: BacklogSilenceStep.Unclosed, Reminders: 2 } ? Reply.Ok("Unclosed") : Reply.Fault($"reminded {_reminders} times in a quarter of an hour"),
            "Slot" => Reply.Ok(held ? "Held" : "Free"),
            "Next" => Reply.Ok(started ? "Started" : "Queued"),
            _ => Reply.Unsupported($"no observation for {machine}"),
        };
    }
}
