using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/activity-wait.kdl against one claude terminal of a ProcessRpcHandler (a <see cref="FeedPty"/> that prints
/// nothing) and the waits another agent makes on it. A wait looks when its process has an event on the bus, and its poll is
/// an hour here: it looks when the scenario says so and at no other time.
///
/// Bindings:
///   prompt / stop                 process.reportActivity {state, lifecycle: hook:UserPromptSubmit | hook:Stop, event}
///   wait                          process.waitActivity {until: idle, afterChange: true}, from a connection of its own
///   lookAndWaitOn / lookAndEnd    a process.state event about the terminal; done when the wait has looked or answered
/// Observed: the terminal's recorded state (Turn: <see cref="ManagedProcess.HandedState"/>, which reads nothing, so a hook
/// that recorded no change shows) and whether the wait has answered (Wait). Worked and Look are the scenario's own memory.
/// </summary>
sealed class ActivityWaitDriver : IScenarioDriver
{
    public const string Fixture = "claude-watched";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly EventBus _bus = new();
    private readonly CancellationTokenSource _end = new();
    private readonly SemaphoreSlim _looked = new(0);
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _self;
    private readonly ManagedProcess _term;
    private readonly string _token;
    private Peer? _waiter;
    private Task? _wait;
    private bool _worked, _due;

    public ActivityWaitDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients)
        {
            Bus = _bus, ActivityWaitPoll = TimeSpan.FromHours(1), ActivityWaitLooked = () => _looked.Release(),
        };
        _self = new Peer(_clients);
        var id = "sw-wait-" + Guid.NewGuid().ToString("N")[..8];
        _term = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, new FeedPty(pid: 1), onExited: null, hasScreen: true) { ProcessTable = () => [] };
        _term.AttachAndStartReading(null);
        _processes.SeedProcessForTest(_term);
        _token = ProcessTokens.Issue(id);
    }

    public async Task<Reply?> StartAsync() =>
        await HookAsync("Stop", ActivityClassifier.Idle) is { } refused ? Reply.Fault($"the fixture's Stop was refused: {refused.Code}") : null;

    public void Dispose()
    {
        _end.Cancel();
        ProcessTokens.Revoke(_term.Model.Id);
        try { _term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "prompt":
                (_worked, _due) = (true, true);
                return await HookAsync("UserPromptSubmit", ActivityClassifier.Working) ?? Reply.Done();
            case "stop":
                _due = true;
                return await HookAsync("Stop", ActivityClassifier.Idle) ?? Reply.Done();
            case "wait":
                _waiter = new Peer(_clients);
                _wait = _processes.HandleAsync("process.waitActivity", _waiter.Client, JsonRpcProtocol.TryParseRequest(
                    JsonRpcProtocol.SerializeRequest(1, "process.waitActivity", new JsonObject
                    {
                        ["processId"] = _term.Model.Id, ["until"] = ActivityClassifier.Idle, ["afterChange"] = true,
                    }))!, _end.Token);
                await LookedAsync(_wait);
                (_worked, _due) = (false, false);
                return Reply.Done();
            case "lookAndWaitOn" or "lookAndEnd":
                if (_wait is not { } wait) return Reply.Fault("nobody waits");
                _bus.Emit(EventTypes.ProcessState, new EventSubject(_term.Model.Id));
                await LookedAsync(wait);
                _due = false;
                return Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    /// <summary>The wait has looked and waits on, or has answered.</summary>
    private async Task LookedAsync(Task wait)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
        var looked = _looked.WaitAsync(over.Token);
        await Task.WhenAny(looked, wait).WaitAsync(Bound);
        if (wait.IsCompleted)
        {
            over.Cancel();
            // Cancelled is not yet gone: until its task is over it stands in the line, and would take the next wait's look.
            await looked.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(Bound);
            await wait;
        }
    }

    private async Task<Reply?> HookAsync(string hook, string state) =>
        Rpc.Refusal(await Rpc.CallAsync(_processes, _self, "process.reportActivity", new JsonObject
        {
            ["processId"] = _term.Model.Id, ["callerToken"] = _token, ["hook"] = ClaudeHookScope.Agent, ["event"] = hook,
            ["state"] = state, ["lifecycle"] = "hook:" + hook,
        }));

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Turn" => _term.HandedState switch
        {
            ActivityClassifier.Idle => Reply.Ok("Rest"),
            ActivityClassifier.Working => Reply.Ok("Working"),
            var other => Reply.Fault($"the terminal's recorded state is {other ?? "none"}"),
        },
        "Wait" => _wait is not { IsCompleted: true } ? Reply.Ok(_wait is null ? "None" : "Waiting")
            : _waiter!.Reply(1) is { } reply && reply.TryGetProperty("result", out var result) && result.GetProperty("outcome").GetString() == "reached"
                ? Reply.Ok("Reached") : Reply.Fault("the wait ended without reaching the state"),
        "Worked" => Reply.Ok(_worked ? "Yes" : "No"),
        "Look" => Reply.Ok(_due ? "Due" : "Current"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
