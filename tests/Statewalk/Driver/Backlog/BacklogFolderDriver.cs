using System.Collections.Concurrent;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-folder-race.kdl against a BacklogService that asks a real ProcessRpcHandler where agents work, as the
/// daemon wires it. The user's agent is a claude terminal of that handler (a <see cref="FeedPty"/> that prints nothing);
/// the items start in fake terminals, and a copy is a plain folder.
///
/// Bindings:
///   withoutGit                 the project's folder cannot be copied from here on
///   opens / closes             the user's claude terminal starts in the folder / exits
///   begin                      the item is queued (or its wait is over) and a tick runs up to its source's answer
///   putOff                     the same, and the tick ends without asking the source
///   startsIn… / waits          the source answers, and the tick ends
///   ends…                      BacklogService.OnExited for the item's terminal
/// Observed: the item's state and where it ran, and who was in the folder at the moment it started.
/// </summary>
sealed class BacklogFolderDriver : IScenarioDriver, IBacklogWorktrees
{
    public const string Fixture = "two-items-in-one-project";
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ProcessRpcHandler _processes;
    private readonly BacklogService _backlog;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sw-folder-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _project;
    private readonly Dictionary<string, string> _items = [];
    private readonly HashSet<string> _live = [];
    private readonly HashSet<string> _beside = [];
    private ManagedProcess? _mine;
    private bool _plain;
    private string? _beginning;
    private TaskCompletionSource _asked = new(), _answer = new();
    private Task _tick = Task.CompletedTask;

    public BacklogFolderDriver()
    {
        _project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        Directory.CreateDirectory(Path.Combine(_project, ".git"));
        _processes = new ProcessRpcHandler(new(), _clients) { ActivityClock = _time };
        _backlog = new BacklogService(new BacklogStore(null), _time, maxRunning: 3)
        {
            NudgeOnChange = false,
            InstanceId = "statewalk",
            ProjectRoot = _ => _project,
            Worktrees = this,
            AgentFolders = _processes.AgentFolders,
            IsLive = _live.Contains,
            Claim = ClaimAsync,
        };
        _backlog.Start = (item, _, cwd, _) =>
        {
            var taken = _mine is not null || _backlog.Store.List().Any(i => i.State == BacklogStates.Running && i.RanIn == _project);
            if (cwd == _project && taken) _beside.Add(item.Id);
            _live.Add("p-" + item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        };
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    /// <summary>Only the item the step names goes on; another whose wait is over too is put off.</summary>
    private async Task<BacklogClaim> ClaimAsync(BacklogItem item, CancellationToken ct)
    {
        if (item.Id != _beginning) return new BacklogClaim(null, Wait: "not its step");
        _asked.TrySetResult();
        await _answer.Task.WaitAsync(Bound, ct);
        return BacklogClaim.None;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "withoutGit":
                Directory.Delete(Path.Combine(_project, ".git"));
                _plain = true;
                break;
            case "opens": _mine = OpenAgent(); break;
            case "closes":
                _mine!.Model.State = ProcessModelState.Exited;
                _mine.Dispose();
                _mine = null;
                break;
            case "begin" or "putOff":
                if (!_items.TryGetValue(r.Instance, out var id))
                    _items[r.Instance] = id = _backlog.Add(new BacklogService.AddRequest("folder:" + _project, "project",
                        BacklogAgents.Claude, "do it", r.Instance, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
                else _time.Advance(BacklogService.FolderRetry);
                (_beginning, _asked, _answer) = (id, new(), new());
                _tick = _backlog.TickAsync(CancellationToken.None);
                await Task.WhenAny(_asked.Task, _tick).WaitAsync(Bound);
                if (_asked.Task.IsCompleted != (r.Action == "begin"))
                    return Reply.Fault($"the item's source was {(_asked.Task.IsCompleted ? "asked" : "not asked")}");
                break;
            case "startsInFolder" or "startsInCopy" or "startsBeside" or "waits":
                _answer.TrySetResult();
                await _tick.WaitAsync(Bound);
                break;
            case "endsInFolder" or "endsInCopy":
                _live.Remove("p-" + _items[r.Instance]);
                _backlog.OnExited("p-" + _items[r.Instance], 0);
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        return Reply.Done();
    }

    private ManagedProcess OpenAgent()
    {
        var agent = new ManagedProcess(new ProcessModel
        {
            Id = "sw-mine-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, new FeedPty(pid: 0), onExited: null, hasScreen: true) { ProcessTable = () => [], StatusClock = _time, LaunchCwd = _project };
        agent.AttachAndStartReading(null);
        _processes.SeedProcessForTest(agent);
        return agent;
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Project" => Reply.Ok(_plain ? "Plain" : "Git"),
        "Agent" => Reply.Ok(_mine is null ? "Away" : "There"),
        "Item" => ObserveItem(instance),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private Reply ObserveItem(string instance)
    {
        if (!_items.TryGetValue(instance, out var id)) return Reply.Ok("Queued");
        if (_backlog.Store.Get(id) is not { } item) return Reply.Fault("the item is gone from the backlog");
        return item.State switch
        {
            BacklogStates.Queued when item.Reason == BacklogService.FolderTakenText || item.Reason == "not its step" => Reply.Ok("Queued"),
            BacklogStates.Queued => Reply.Fault($"it waits without its reason: {item.Reason}"),
            BacklogStates.Starting => Reply.Ok("Starting"),
            BacklogStates.Running => Reply.Ok(_beside.Contains(id) ? "Beside" : item.RanIn == _project ? "InFolder" : "InCopy"),
            BacklogStates.Failed => Reply.Fault($"it failed: {item.Reason}"),
            _ => Reply.Ok("Ended"),
        };
    }

    public Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
    {
        if (_plain) return Task.FromResult<BacklogWorktree?>(null);
        var planned = new BacklogWorktree(Path.Combine(_root, itemId), "bl/" + itemId, "base", checkout);
        if (record is not null && !record(planned)) throw new BacklogWorktreeNotRecordedException();
        Directory.CreateDirectory(planned.Path);
        return Task.FromResult<BacklogWorktree?>(planned);
    }

    public Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct) => Task.FromResult("removed");

    public void Dispose()
    {
        _answer.TrySetResult();
        try { _mine?.Dispose(); } catch (Exception) { }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
