using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Checks;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/check-announce-race.kdl: a real CheckStore with one run, and what it announces.
///
/// Bindings: finds = Update and ends = Finish, each parked at <c>checks.announcing</c>; findingsSaid… and endSaid = the rest of it.
/// Observed: the run in the store, and the state it had in the last word that went out, with the number of words when it is wrong.
/// </summary>
sealed class CheckAnnounceDriver : IScenarioDriver
{
    public const string Fixture = "a-check-under-way";
    private const string Point = "checks.announcing", Run = "r-1";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly CheckStore _store = new();
    private readonly ConcurrentQueue<string> _heard = new();
    private readonly Dictionary<string, Task> _calls = new(StringComparer.Ordinal);
    private string _miscount = "";

    public Task<Reply?> StartAsync()
    {
        _store.Changed = (run, _) => _heard.Enqueue(run.State);
        _store.Begin(new CheckRun { Id = Run, Kind = "build", Tool = "dotnet" });
        foreach (var who in (string[])["findings", "end"]) _seams.Arm(who, Point);
        return Task.FromResult<Reply?>(null);
    }

    public void Dispose() => _seams.Dispose();

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "finds": return await MakeAsync("findings", () => _store.Update(Run, new CheckCounts(0, 1, 0, 0, 0), [], [], false));
            case "ends": return await MakeAsync("end", () => _store.Finish(Run, CheckStates.Passed, 0));
            case "findingsSaid" or "findingsSaidLate": return await SayAsync("findings");
            case "endSaid": return await SayAsync("end");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> MakeAsync(string who, Func<bool> change)
    {
        _calls[who] = SeamControl.Start(who, () => Task.FromResult(change()));
        return await _seams.UntilParkedAsync(who, Point) ? Reply.Done() : Reply.Fault($"the {who} never came to be announced");
    }

    private async Task<Reply> SayAsync(string who)
    {
        if (!_seams.Go(who)) return Reply.Fault($"the {who} had nothing to announce");
        await _calls[who].WaitAsync(Bound);
        // The start, and each change made so far: whoever comes says all that is in line, and nothing twice.
        if (_heard.Count != 1 + _calls.Count) _miscount = $" ({_heard.Count} words for {1 + _calls.Count} changes)";
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Run" => State(_store.Get(Run)?.State),
        "Window" => State(_heard.LastOrDefault(), _miscount),
        "Findings" or "End" => Reply.Ok(!_calls.TryGetValue(instance, out var call) ? "Idle" : call.IsCompleted ? "Said" : "Made"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private static Reply State(string? state, string miscount = "") => Reply.Ok(state switch
    {
        CheckStates.Running => "Running",
        CheckStates.Passed => "Ended",
        _ => $"Other({state})",
    } + miscount);
}
