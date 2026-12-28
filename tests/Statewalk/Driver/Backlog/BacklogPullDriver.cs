using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-pull-race.kdl against a real BacklogService and BacklogSources; the tracker is this driver, with one task.
///
/// Bindings:
///   queuedAgain   BacklogService.OnExited, the release it asks for, and Retry
///   closed        the task is closed in the tracker
///   asks…         BacklogSources.PullAsync, up to the tracker, which makes its answer
///   answered…     the tracker sends that answer; the rest of the pull
/// Observed: the item in the store, the tracker's task, and what the task was when the answer under way was made.
/// </summary>
sealed class BacklogPullDriver : IScenarioDriver, IBacklogSource
{
    public const string Fixture = "an-imported-item-at-work";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly string _root = Directory.CreateTempSubdirectory("sw-pull-").FullName;
    private readonly BacklogService _backlog;
    private readonly BacklogSources _sources;
    private volatile bool _live;
    private volatile string _task = "Ready";
    /// <summary>What the task was when the answer under way was made; null while the tracker is asked nothing.</summary>
    private volatile string? _asked;
    private TaskCompletionSource? _answer;
    private Task _pull = Task.CompletedTask;
    private string _id = "";

    public BacklogPullDriver()
    {
        _backlog = new BacklogService(new BacklogStore(null), TimeProvider.System, maxRunning: 1)
        {
            NudgeOnChange = false,
            InstanceId = "statewalk",
            Host = "box",
            ProjectRoot = _ => _root,
            IsLive = _ => _live,
        };
        _backlog.Start = (_, _, _, _) =>
        {
            _live = true;
            return Task.FromResult(BacklogStartResult.Started("p-1"));
        };
        _sources = new BacklogSources(_backlog, [this]) { PullOnAdd = false };
    }

    public async Task<Reply?> StartAsync()
    {
        if (_sources.Add(Kind, "web", "WEB", new Dictionary<string, string>(), new()).Source is null) return Reply.Fault("the source was refused");
        await _sources.PullAsync(CancellationToken.None);
        await _backlog.TickAsync(CancellationToken.None);
        _id = _backlog.List().Single().Id;
        _answer = NewAnswer();
        return null;
    }

    private static TaskCompletionSource NewAnswer() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "queuedAgain":
                _live = false;
                _backlog.OnExited("p-1", 1);
                await _sources.EndingsSettled().WaitAsync(Bound);
                return _backlog.Retry(_id).Outcome is var retried and not BacklogService.Outcome.Done
                    ? Reply.Fault($"the retry was refused: {retried}") : Reply.Done();
            case "closed":
                _task = "Closed";
                return Reply.Done();
            case "asksTaken" or "asksReady" or "asksClosed":
                _pull = _sources.PullAsync(CancellationToken.None);
                return _asked is null ? Reply.Fault("the tracker was not asked") : Reply.Done();
            case "answeredTaken" or "answeredReady" or "answeredClosed":
                (var answer, _answer) = (_answer!, NewAnswer());
                answer.SetResult();
                await _pull.WaitAsync(Bound);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Item" => _backlog.Store.Get(_id)?.State switch
        {
            null => "Gone",
            BacklogStates.Running => "Running",
            BacklogStates.Queued => "Queued",
            var other => $"Other({other})",
        },
        "Task" => _task,
        "Pull" => _asked is { } then ? "Asked" + then : "Idle",
        _ => $"no observation for {machine}",
    }));

    // ---- the tracker ------------------------------------------------------------------------------------------------

    public string Kind => "statewalk";
    public IReadOnlyList<SourceSetting> Settings => [];
    public string? CheckSettings(IReadOnlyDictionary<string, string> settings) => null;

    public async Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct)
    {
        var open = _task == "Ready" ? new[] { new SourceItem("T-1", "one", "do it", null, BacklogPriority.Normal) } : [];
        // The fixture's own pull is answered at once.
        if (_answer is { } answer)
        {
            _asked = _task;
            await answer.Task.WaitAsync(ct);
            _asked = null;
        }
        return new SourcePull(open, Complete: true);
    }

    public Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, BacklogLease? last, CancellationToken ct)
    {
        _task = "Taken";
        return Task.FromResult<SourceClaim>(new SourceClaim.Claimed(new SourceLease("grant", null, TimeSpan.FromMinutes(5))));
    }

    public Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct) =>
        Task.FromResult<SourceRenewal>(new SourceRenewal.Renewed(new SourceLease(null, null, TimeSpan.FromMinutes(5))));

    public Task<string> CompleteAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct) =>
        throw new InvalidOperationException("the run ended badly: its task is not to be closed");

    public Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, BacklogLease lease, string why, CancellationToken ct)
    {
        _task = "Ready";
        return Task.FromResult("back to todo");
    }

    public string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease) => null;

    public void Dispose()
    {
        _answer?.TrySetResult();
        _sources.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
