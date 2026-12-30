using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-removed-import.kdl against a real BacklogService and BacklogSources on a backlog.db; the tracker is this driver, with
/// one task.
///
/// Bindings:
///   pull…                                  BacklogSources.PullAsync
///   start                                  BacklogService.TickAsync, which claims the task
///   end-badly, end-well                    BacklogService.OnExited, for the second after its agent's closing word (SetLanding), and what the tracker is told of it
///   remove-…                               BacklogService.Remove
///   clear-failed, forget-finished          BacklogService.ClearEnded
///   drop-failed                            enough newer ended items, and an end that has the oldest dropped
///   reopen                                 the task is opened again in the tracker
/// Observed: the item in the store, its ref on the source's list as the file has it, and the tracker's task. The driver's own: that the item
/// was here before (an item that left is as absent as one that never came), and that it was taken out unfinished.
/// </summary>
sealed class BacklogRemovedImportDriver : IScenarioDriver, IBacklogSource
{
    public const string Fixture = "one-ready-task";
    private const string Ref = "T-1";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly string _root;
    private readonly BacklogService _backlog;
    private readonly BacklogSources _sources;
    private readonly HashSet<string> _live = [];
    private volatile string _task = "Ready";
    private bool _wasHere, _takenOut;
    private int _runs;

    public BacklogRemovedImportDriver(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        _backlog = new BacklogService(new BacklogStore(Db), TimeProvider.System, maxRunning: 1)
        {
            NudgeOnChange = false,
            InstanceId = "statewalk",
            Host = "box",
            ProjectRoot = _ => _root,
            IsLive = _live.Contains,
        };
        _backlog.Start = (_, _, _, _) =>
        {
            var pid = "p-" + ++_runs;
            _live.Add(pid);
            return Task.FromResult(BacklogStartResult.Started(pid));
        };
        _sources = new BacklogSources(_backlog, [this]) { PullOnAdd = false };
    }

    private string Db => Path.Combine(_root, "backlog.db");
    private BacklogItem? Item => _backlog.List().SingleOrDefault(i => i.Source?.Ref == Ref);

    public Task<Reply?> StartAsync() => Task.FromResult(
        _sources.Add(Kind, "web", "WEB", new Dictionary<string, string>(), new()).Source is null ? Reply.Fault("the source was refused") : null);

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "pull" or "pull-leaves-it-out": await _sources.PullAsync(CancellationToken.None).WaitAsync(Bound); break;
            case "start": await _backlog.TickAsync(CancellationToken.None).WaitAsync(Bound); break;
            case "end-badly": End(Item!.ProcessId!, 1); break;
            case "end-well":
                if (_backlog.SetLanding(Item!.Id, BacklogLanding.Landed, Item.ProcessId) is var said and not BacklogService.Outcome.Done) return Reply.Refused(said.ToString(), "its closing word");
                End(Item!.ProcessId!, 0);
                break;
            case "remove-queued" or "remove-running" or "remove-failed":
                _takenOut = true;
                if (_backlog.Remove(Item!.Id) is var removed and not BacklogService.Outcome.Done) return Reply.Refused(removed.ToString(), "the removal");
                break;
            case "clear-failed" or "forget-finished":
                _takenOut |= r.Action == "clear-failed";
                if (_backlog.ClearEnded(null) is var cleared && cleared.Outcome != BacklogService.Outcome.Done) return Reply.Refused(cleared.Outcome.ToString(), "clearing what has ended");
                break;
            case "drop-failed":
                _takenOut = true;
                var item = Item!;
                _backlog.Store.Put(Enumerable.Range(0, BacklogService.MaxEnded + 1).Select(n => item with
                {
                    Id = "other-" + n, Source = null, State = BacklogStates.Finished, EndedAt = item.EndedAt!.Value.AddMinutes(1), Lease = null,
                }).ToArray());
                _backlog.Store.Put(item with { Id = "last", Source = null, State = BacklogStates.Running, ProcessId = "p-last", Lease = null });
                End("p-last", 0);
                break;
            case "reopen": _task = "Ready"; break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        await _sources.EndingsSettled().WaitAsync(Bound);
        _wasHere |= Item is not null;
        return Reply.Done();
    }

    private void End(string pid, int exitCode)
    {
        _live.Remove(pid);
        _backlog.OnExited(pid, exitCode);
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Item" => Item switch
        {
            null => _wasHere ? "Left" : "Absent",
            { State: BacklogStates.Queued } => "Queued",
            { State: BacklogStates.Running } => "Running",
            { State: BacklogStates.Finished } over => over.Succeeded ? "Finished" : "Failed",
            var other => $"Other({other.State})",
        },
        "Task" => _task,
        "Noted" => new BacklogStore(Db).Sources().Single().Dismissed.Contains(Ref) ? "Yes" : "No",
        "Out" => _takenOut ? "Yes" : "No",
        _ => $"no observation for {machine}",
    }));

    // ---- the tracker ------------------------------------------------------------------------------------------------

    public string Kind => "statewalk";
    public IReadOnlyList<SourceSetting> Settings => [];
    public string? CheckSettings(IReadOnlyDictionary<string, string> settings) => null;

    public Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct) => Task.FromResult(new SourcePull(
        _task == "Ready" ? [new SourceItem(Ref, "one", "do it", null, BacklogPriority.Normal)] : [], Complete: true));

    public Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, BacklogLease? last, CancellationToken ct)
    {
        _task = "Held";
        return Task.FromResult<SourceClaim>(new SourceClaim.Claimed(new SourceLease("grant", null, TimeSpan.FromMinutes(5))));
    }

    public Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct) =>
        Task.FromResult<SourceRenewal>(new SourceRenewal.Renewed(new SourceLease(null, null, TimeSpan.FromMinutes(5))));

    public Task<string> CompleteAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct)
    {
        _task = "Closed";
        return Task.FromResult("done");
    }

    public Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, BacklogLease lease, string why, CancellationToken ct)
    {
        _task = "Ready";
        return Task.FromResult("back to todo");
    }

    public string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease) => null;

    public void Dispose()
    {
        _sources.Dispose();
        _backlog.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
