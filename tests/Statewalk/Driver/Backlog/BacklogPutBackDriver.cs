using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Projects;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-put-back.kdl against a real BacklogService and the sentences of BacklogRpcHandler; the planner is this driver.
///
/// Bindings:
///   put-back…, let-go…   BacklogService.SetHeld, as from a window
///   begin…               BacklogService.PlanNextAsync, up to the planner
///   keep…, do-without…   the planner gives a plan with or without the dependency; the rest of PlanNextAsync
///   no-plan…             the planner gives none
/// Observed: the store, what the planner was told, and the sentence that was sent of each item when it was last announced (BacklogService.Changed).
/// </summary>
sealed class BacklogPutBackDriver : IScenarioDriver, IPlanWriter
{
    public const string Fixture = "three-items-in-a-chain";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private static readonly string Head = new('a', 40);

    private readonly string _root = Directory.CreateTempSubdirectory("sw-put-back-").FullName;
    private readonly BacklogService _backlog;
    private readonly BacklogRpcHandler _handler;
    private readonly Dictionary<string, string?> _said = [];
    private readonly Dictionary<string, string> _ids = [];
    private TaskCompletionSource<PlanRequest> _asked = NewSource<PlanRequest>();
    private TaskCompletionSource<PlanAnswer> _answer = NewSource<PlanAnswer>();
    private PlanRequest? _request;
    private Task<bool> _planning = Task.FromResult(false);

    public BacklogPutBackDriver()
    {
        _backlog = new BacklogService(new BacklogStore(null), TimeProvider.System, maxRunning: 1, plansFirst: true)
        {
            NudgeOnChange = false,
            InstanceId = "statewalk",
            Host = "box",
            Home = _root,
            ProjectRoot = _ => _root,
            PlanWriter = this,
            PlanFolders = new Copies(_root),
            ReadMain = (_, _, _) => Task.FromResult(new MainNow(Head, [])),
        };
        _handler = new BacklogRpcHandler(_backlog, new ProjectRegistry(null, TimeProvider.System, home: _root));
        _backlog.Changed = i => _said[i.Id] = _handler.WhyWaits(_backlog.Store.Get(i.Id) ?? i);
    }

    private static TaskCompletionSource<T> NewSource<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<Reply?> StartAsync()
    {
        foreach (var (name, needs) in new[] { ("x", ""), ("a", "x"), ("b", "a") })
        {
            _ids[name] = _backlog.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, name, null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
            if (_backlog.SetPlan(_ids[name], Plan(name, needs), 0).Problem is { } problem) return Task.FromResult<Reply?>(Reply.Fault(problem));
        }
        return Task.FromResult<Reply?>(null);
    }

    private WorkPlan Plan(string path, string needs) => new()
    {
        Revision = 0, Summary = "s", Touches = [path], DependsOn = needs == "" ? [] : [_ids[needs]], CheckedCommit = Head, CheckedAt = DateTime.UtcNow,
        WrittenBy = "statewalk", WrittenAt = DateTime.UtcNow,
    };

    public async Task<Reply> PerformAsync(Request r)
    {
        var action = r.Action ?? "";
        if (r.Machine == "Needed")
        {
            var held = action.StartsWith("put-back", StringComparison.Ordinal);
            if (_backlog.SetHeld(_ids["x"], held).Outcome is var outcome and not BacklogService.Outcome.Done) return Reply.Fault($"refused: {outcome}");
        }
        else if (action.StartsWith("begin", StringComparison.Ordinal))
        {
            (_asked, _answer) = (NewSource<PlanRequest>(), NewSource<PlanAnswer>());
            _planning = _backlog.PlanNextAsync(CancellationToken.None);
            if (await Task.WhenAny(_asked.Task, _planning).WaitAsync(Bound) == _planning) return Reply.Fault("no planner was asked");
            _request = await _asked.Task;
        }
        else if (r.Machine == "Direct")
        {
            _answer.SetResult(action.StartsWith("no-plan", StringComparison.Ordinal) ? new PlanAnswer(null, "no answer")
                : new PlanAnswer(Plan("a", action.StartsWith("keep", StringComparison.Ordinal) ? "x" : "")));
            await _planning.WaitAsync(Bound);
            _request = null;
        }
        else return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        _backlog.Settle();
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var item = _backlog.Store.Get(_ids[instance])!;
        var said = _said.GetValueOrDefault(item.Id) ?? "";
        var behind = said.Contains("You put back “x”", StringComparison.Ordinal);
        return Task.FromResult(Reply.Ok(machine switch
        {
            "Needed" => item.HeldAt is null ? "Open" : said.Contains("2 items wait behind it", StringComparison.Ordinal) ? "Holds" : said.Contains("behind", StringComparison.Ordinal) ? $"Other({said})" : "Alone",
            "Second" => item.PlanAskedAt is not null ? "Asked" : behind ? "Behind" : "Waits",
            "Direct" when item.Plan!.DependsOn.Count == 0 => item.State == BacklogStates.Ready ? "Free" : $"Other({item.State})",
            "Direct" when _request is { } request => !behind ? "WritingOpen"
                : request.Beside.Any(i => i.PutBack is { } told && told == _backlog.Store.Get(told.ItemId)?.PutBack) ? "Writing" : "WritingLate",
            "Direct" when item.PlanAskedAt is not null => behind ? "Asked" : "AskedOpen",
            "Direct" => behind ? "Kept" : "Waits",
            _ => $"no observation for {machine}",
        }));
    }

    // ---- the planner ------------------------------------------------------------------------------------------------

    public Task<PlanAnswer> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct)
    {
        _asked.TrySetResult(request);
        return _answer.Task;
    }

    public Task<OverviewAnswer> LookOverAsync(OverviewRequest request, string folder, CancellationToken ct) =>
        throw new InvalidOperationException("every item has a plan: nothing is to be looked over");

    private sealed class Copies(string root) : IBacklogWorktrees
    {
        public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
        {
            var planned = new BacklogWorktree(Path.Combine(root, itemId), "plan/" + itemId, at!, checkout);
            return Task.FromResult(record?.Invoke(planned) == false ? null : planned);
        }

        public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct) => Task.FromResult("removed");
    }

    public void Dispose()
    {
        _answer.TrySetResult(new PlanAnswer(null, "over"));
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
