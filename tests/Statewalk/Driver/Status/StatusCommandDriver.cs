using System.Collections;
using System.Reflection;
using BeagleTerm.SessionServer.StatusItems;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/status-command-race.kdl: a real StatusCommandRunner over its StatusItemStore, with one command that a click has started.
///
/// Bindings: takesOut… = the first window configures nothing; leaves… = it is gone (Release); putsBack… = a second window configures
/// the command; each parks as it writes the bar (<c>status.item.writing</c>), or waits before it. lands, comesBehind and dropped =
/// the program the driver plays ends; its result parks at the same point, waits, or is dropped. The other steps let one go on, and
/// with it whoever waited. The point <c>status.run.over</c> only says that a run has ended.
/// Observed: the ids that are configured, the item in the store, and where each of the three is.
/// </summary>
sealed class StatusCommandDriver : IScenarioDriver
{
    public const string Fixture = "a-command-on-the-status-bar";
    private const string Writing = "status.item.writing", Over = "status.run.over";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private static readonly StatusCommandSpec Spec = new("ai", "AI", "ai-usage", IntervalSeconds: null, 10);

    private readonly SeamControl _seams = new();
    private readonly StatusItemStore _bar = new();
    private readonly StatusCommandRunner _runner;
    private readonly TaskCompletionSource<StatusCommandResult> _program = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, Task> _windows = new(StringComparer.Ordinal);

    public StatusCommandDriver() => _runner = new StatusCommandRunner(_bar, TimeProvider.System, (_, _) => _program.Task);

    public async Task<Reply?> StartAsync()
    {
        _runner.Configure("w1", [Spec]);
        var clicked = "";
        await SeamControl.Start("result", () => { clicked = _runner.RunNow(Spec.Id); return Task.CompletedTask; });
        // From here on: the click itself writes the item too, to show that it runs.
        _seams.Arm("takeOut", Writing);
        _seams.Arm("putBack", Writing);
        _seams.Arm("result", Writing, Over);
        return clicked == "started" ? null : Reply.Fault($"the click was answered {clicked}");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _program.TrySetCanceled();
        _runner.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "takesOut" or "takesOutBehind": Change("takeOut", () => _runner.Configure("w1", [])); break;
            case "leaves" or "leavesBehind": Change("takeOut", () => _runner.Release("w1")); break;
            case "putsBack" or "putsBackBehind": Change("putBack", () => _runner.Configure("w2", [Spec])); break;
            case "lands" or "comesBehind" or "dropped": _program.SetResult(new StatusCommandResult("result", "", 0, false, false, false)); break;
            case "takenOut" or "takenOutThenBack":
                if (await GoOnAsync("takeOut") is { } notOut) return notOut;
                break;
            case "isBack":
                if (await GoOnAsync("putBack") is { } notBack) return notBack;
                break;
            case "landed" or "landedThenOut":
                if (!_seams.Go("result")) return Reply.Fault("no result was about to be shown");
                if (!await _seams.UntilParkedAsync("result", Over)) return Reply.Fault("the run never ended");
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        // Who has nobody to wait for comes to its point however slow the machine is; what is not there after all is observed.
        switch (r.Action)
        {
            case "takesOut" or "leaves" or "landedThenOut": await _seams.UntilParkedAsync("takeOut", Writing); break;
            case "putsBack" or "takenOutThenBack": await _seams.UntilParkedAsync("putBack", Writing); break;
            case "lands": await _seams.UntilParkedAsync("result", Writing); break;
            case "dropped": await _seams.UntilParkedAsync("result", Over); break;
            case "takenOut" when _program.Task.IsCompleted && !_over.Task.IsCompleted: await _seams.UntilParkedAsync("result", Over); break;
        }
        // Each of the three is at its point, through, or waits for the one that is.
        foreach (var (who, call) in _windows) await _seams.SettleAsync(who, call);
        if (_program.Task.IsCompleted && !_over.Task.IsCompleted && await _seams.SettleAsync("result", _over.Task) == Over)
        {
            _over.SetResult();
            _seams.Go("result");
        }
        return Reply.Done();
    }

    private void Change(string who, Action change) =>
        _windows[who] = SeamControl.Start(who, () => { change(); return Task.CompletedTask; });

    /// <summary>
    /// Read past the runner's lock: whoever is parked between the two tables holds it. Nobody writes the table while a step's
    /// result is looked at.
    /// </summary>
    private bool IsConfigured() => ((IDictionary)Entries.GetValue(_runner)!).Contains(Spec.Id);

    private static readonly FieldInfo Entries =
        typeof(StatusCommandRunner).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private async Task<Reply?> GoOnAsync(string who)
    {
        if (!_seams.Go(who)) return Reply.Fault($"{who} was not changing anything");
        await _windows[who].WaitAsync(Bound);
        return null;
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Command" => Reply.Ok(IsConfigured() ? "Configured" : "Out"),
        "Bar" => Reply.Ok(_bar.Get(StatusItemStore.ConfiguredId(Spec.Id)) is null ? "Without" : "Shown"),
        "TakeOut" or "PutBack" => Reply.Ok(!_windows.TryGetValue(instance, out var call) ? "Idle"
            : call.IsCompleted ? "Done" : _seams.ParkedAt(instance) is not null ? "Changing" : "Waits"),
        "Result" => Reply.Ok(!_program.Task.IsCompleted ? "OnItsWay" : _over.Task.IsCompleted ? "Done"
            : _seams.ParkedAt("result") == Writing ? "Landing" : "Waits"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
