using System.Collections;
using System.Reflection;
using BeagleTerm.SessionServer.StatusItems;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/status-command-race.kdl: a real StatusCommandRunner over its StatusItemStore, with one command that a click has started.
///
/// Bindings: takesOut… = the first window configures nothing; putsBack… = a second window configures the command; each parks at
/// <c>status.configured</c>, or waits before it. lands, comesBehind and dropped = the program the driver plays ends; its result
/// parks at <c>status.landing</c>, waits, or is dropped. The other steps let one go on, and with it whoever waited.
/// Observed: the ids that are configured, the item in the store, and where each of the three is.
/// </summary>
sealed class StatusCommandDriver : IScenarioDriver
{
    public const string Fixture = "a-command-on-the-status-bar";
    private const string Configured = "status.configured", Landing = "status.landing", Over = "status.run.over";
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
        _seams.Arm("takeOut", Configured);
        _seams.Arm("putBack", Configured);
        _seams.Arm("result", Landing, Over);
        var clicked = "";
        await SeamControl.Start("result", () => { clicked = _runner.RunNow(Spec.Id); return Task.CompletedTask; });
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
            case "takesOut" or "takesOutBehind": Configure("takeOut", "w1", []); break;
            case "putsBack" or "putsBackBehind": Configure("putBack", "w2", [Spec]); break;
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
        // Each of the three is at its point, through, or waits for the one that is.
        foreach (var (who, call) in _windows) await _seams.SettleAsync(who, call);
        if (_program.Task.IsCompleted && !_over.Task.IsCompleted && await _seams.SettleAsync("result", _over.Task) == Over)
        {
            _over.SetResult();
            _seams.Go("result");
        }
        return Reply.Done();
    }

    private void Configure(string who, string window, IReadOnlyList<StatusCommandSpec> specs) =>
        _windows[who] = SeamControl.Start(who, () => { _runner.Configure(window, specs); return Task.CompletedTask; });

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
            : _seams.ParkedAt("result") == Landing ? "Landing" : "Waits"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
