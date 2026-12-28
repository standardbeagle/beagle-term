using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-lease-end-race.kdl against a real BacklogService and BacklogSources; the tracker is this driver, with one task.
///
/// Bindings:
///   exits                      BacklogService.OnExited, up to its word that the item changed
///   report…                    the rest of that call
///   removed…                   BacklogService.Remove, up to its word that the item is gone
///   removal…                   the rest of that call
///   retried…                   BacklogService.Retry and a tick
///   passAsks                   BacklogSources.RenewAsync
///   answered…                  the tracker answers the release it was sent
/// The two words are the service's own callbacks (Changed, Removed), so no pause point is needed.
/// Observed: the item in the store, how far the two calls are, and what the tracker was told.
/// </summary>
sealed class BacklogLeaseEndDriver : IScenarioDriver, IBacklogSource
{
    public const string Fixture = "an-imported-run-about-to-end";
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(2);

    /// <summary>A call of the service that stops at a word of its own until a step lets it go on.</summary>
    private sealed class Call : IDisposable
    {
        private readonly ManualResetEventSlim _go = new();
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _call;

        public string State => _call is null ? "Idle" : _call.IsCompleted ? "Done" : "Between";

        public async Task BeginAsync(Action call)
        {
            _call = Task.Run(call);
            await Task.WhenAny(_stopped.Task, _call).WaitAsync(Bound);
        }

        /// <summary>Called from within the call. The first time only.</summary>
        public void Stop()
        {
            if (_stopped.TrySetResult() && !_go.Wait(Bound)) throw new TimeoutException("no step let the call go on");
        }

        public Task EndAsync()
        {
            _go.Set();
            return _call!.WaitAsync(Bound);
        }

        public void Dispose() => _go.Set();
    }

    private readonly string _root = Directory.CreateTempSubdirectory("sw-lease-end-").FullName;
    private readonly BacklogService _backlog;
    private readonly BacklogSources _sources;
    private readonly HashSet<string> _live = [];
    private readonly Call _report = new(), _removal = new();
    private readonly object _tracker = new();
    private TaskCompletionSource _asked = NewSignal(), _answer = NewSignal();
    private string _id = "";
    private int _runs;
    /// <summary>How often the task was given back since it was last taken; null before that.</summary>
    private int? _givenBack;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BacklogLeaseEndDriver()
    {
        _backlog = new BacklogService(new BacklogStore(null), TimeProvider.System, maxRunning: 3)
        {
            NudgeOnChange = false,
            InstanceId = "statewalk",
            Host = "box",
            ProjectRoot = _ => _root,
            IsLive = pid => { lock (_live) return _live.Contains(pid); },
            Changed = item => { if (item.State == BacklogStates.Finished) _report.Stop(); },
            Removed = _ => _removal.Stop(),
        };
        _backlog.Start = (_, _, _, _) =>
        {
            var pid = "p-" + ++_runs;
            lock (_live) _live.Add(pid);
            return Task.FromResult(BacklogStartResult.Started(pid));
        };
        _sources = new BacklogSources(_backlog, [this]) { PullOnAdd = false };
    }

    public async Task<Reply?> StartAsync()
    {
        if (_sources.Add(Kind, "web", "WEB", new Dictionary<string, string>(), new()).Source is null) return Reply.Fault("the source was refused");
        await _sources.PullAsync(CancellationToken.None);
        await _backlog.TickAsync(CancellationToken.None);
        _id = _backlog.List().Single().Id;
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "exits":
                lock (_live) _live.Remove("p-1");
                await _report.BeginAsync(() => _backlog.OnExited("p-1", 1));
                break;
            case "reportAsks" or "reportLeavesIt": await _report.EndAsync(); break;
            case "removedRunning" or "removedOwing" or "removedWhileAsking" or "removedSettled":
                var outcome = BacklogService.Outcome.Done;
                await _removal.BeginAsync(() => outcome = _backlog.Remove(_id));
                if (outcome != BacklogService.Outcome.Done) return Reply.Fault($"the removal was refused: {outcome}");
                break;
            case "removalReturns": await _removal.EndAsync(); break;
            case "retriedOwing" or "retriedSettled":
                if (_backlog.Retry(_id).Outcome is var retried and not BacklogService.Outcome.Done) return Reply.Fault($"the retry was refused: {retried}");
                await _backlog.TickAsync(CancellationToken.None);
                break;
            case "passAsks": await _sources.RenewAsync(CancellationToken.None); break;
            case "answered" or "answeredForGone":
                TaskCompletionSource answer;
                lock (_tracker) (answer, _asked, _answer) = (_answer, NewSignal(), NewSignal());
                answer.SetResult();
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        // Whatever the step had given back has reached the tracker, or there was nothing to give back.
        await Task.WhenAny(_sources.EndingsSettled(), _asked.Task).WaitAsync(Bound);
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        lock (_tracker)
            return Task.FromResult(machine switch
            {
                "Item" => ObserveItem(),
                "Report" => Reply.Ok(_report.State),
                "Removal" => Reply.Ok(_removal.State),
                "End" => Reply.Ok(_asked.Task.IsCompleted ? "Asking" : "Free"),
                "Task" => _givenBack is { } times ? Reply.Ok(times switch { 0 => "Taken", 1 => "Ready", _ => "TwiceBack" })
                    : Reply.Fault("the task was never taken"),
                _ => Reply.Unsupported($"no observation for {machine}"),
            });
    }

    private Reply ObserveItem() => _backlog.Store.Get(_id) switch
    {
        null => Reply.Ok("Out"),
        { State: BacklogStates.Running } => Reply.Ok(_runs == 1 ? "Running" : "SecondRun"),
        { State: BacklogStates.Finished } over => Reply.Ok(over.Lease is { IsHeld: true } ? "Over" : "Settled"),
        var other => Reply.Fault($"the item is {other.State}: {other.Reason}"),
    };

    // ---- the tracker ------------------------------------------------------------------------------------------------

    public string Kind => "statewalk";
    public IReadOnlyList<SourceSetting> Settings => [];
    public string? CheckSettings(IReadOnlyDictionary<string, string> settings) => null;

    public Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct) =>
        Task.FromResult(new SourcePull([new SourceItem("T-1", "one", "do it", null, BacklogPriority.Normal)], Complete: true));

    public Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, BacklogLease? last, CancellationToken ct)
    {
        lock (_tracker) _givenBack = 0;
        return Task.FromResult<SourceClaim>(new SourceClaim.Claimed(new SourceLease("grant", null, TimeSpan.FromMinutes(5))));
    }

    public Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct) =>
        Task.FromResult<SourceRenewal>(new SourceRenewal.Renewed(new SourceLease(null, null, TimeSpan.FromMinutes(5))));

    public Task<string> CompleteAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct) =>
        throw new InvalidOperationException("the run ended badly: its task is not to be closed");

    public async Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, BacklogLease lease, string why, CancellationToken ct)
    {
        Task answer;
        lock (_tracker)
        {
            answer = _answer.Task;
            _asked.TrySetResult();
        }
        await answer.WaitAsync(Bound, ct);
        lock (_tracker) _givenBack++;
        return "back to todo";
    }

    public string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease) => null;

    public void Dispose()
    {
        _report.Dispose();
        _removal.Dispose();
        _answer.TrySetResult();
        _sources.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
