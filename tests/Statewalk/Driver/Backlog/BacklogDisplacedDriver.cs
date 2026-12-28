using BeagleTerm.SessionServer.Backlog;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-displaced.kdl against two real BacklogService objects on one backlog.db, each with a store of its own.
///
/// Bindings:
///   otherTakes, otherRestarts   a new service reads the file, as a server that binds the path does
///   notices                     BacklogService.GiveUp, as SessionServer.Endpoint.cs calls it
///   oldGoes                     the first service is not called again, and its process counts as gone
///   old…, other…                BacklogService.TickAsync, and OnExited for an agent's end
/// A start of the first service is held where it asks the item's source, which is before its terminal is on record.
/// Observed: the terminals each service has asked for, and the row as a store of the driver's own reads it.
/// </summary>
sealed class BacklogDisplacedDriver : IScenarioDriver
{
    public const string Fixture = "two-servers-one-backlog";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private static readonly BacklogOwner OldProcess = new(1001, 1), OtherProcess = new(1002, 2);

    private readonly string _root = Directory.CreateTempSubdirectory("sw-displaced-").FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly Server _old;
    private Server? _other;
    private int _others;
    private bool _oldGone, _noted;
    private string _path = "Own";
    private string _id = "";

    public BacklogDisplacedDriver() => _old = new Server(this, "old", OldProcess) { Holds = true };

    private string Db => Path.Combine(_root, "backlog.db");

    /// <summary>One session server's backlog, and the terminals it opened.</summary>
    private sealed class Server
    {
        public readonly BacklogService Backlog;
        public readonly List<string> Opened = [];
        public readonly HashSet<string> Live = [];
        /// <summary>Whether a tick may start something; off, it only looks after what is there.</summary>
        public bool MayStart;
        public bool Holds;
        public TaskCompletionSource? Held;
        public Task Tick = Task.CompletedTask;

        public Server(BacklogDisplacedDriver driver, string instance, BacklogOwner owner)
        {
            Backlog = new BacklogService(new BacklogStore(driver.Db), driver._time, maxRunning: 1, owner: owner,
                ownerLives: o => o == OtherProcess || !driver._oldGone)
            {
                NudgeOnChange = false,
                InstanceId = instance,
                Host = "box",
                ProjectRoot = _ => driver._root,
                IsLive = Live.Contains,
                HasSession = () => MayStart,
                Claim = async (_, _) =>
                {
                    if (!Holds) return BacklogClaim.None;
                    Held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await Held.Task;
                    Held = null;
                    return BacklogClaim.None;
                },
            };
            Backlog.Start = (_, _, _, _) =>
            {
                var pid = $"{instance}-{Opened.Count + 1}";
                Opened.Add(pid);
                Live.Add(pid);
                return Task.FromResult(BacklogStartResult.Started(pid));
            };
        }

        public async Task TickAsync(bool mayStart)
        {
            MayStart = mayStart;
            try { await Backlog.TickAsync(CancellationToken.None).WaitAsync(Bound); }
            finally { MayStart = false; }
        }

        public void EndAgent()
        {
            var pid = Live.Single();
            Live.Remove(pid);
            Backlog.OnExited(pid, 0);
        }
    }

    public Task<Reply?> StartAsync()
    {
        var added = _old.Backlog.Add(new BacklogService.AddRequest("web", "WEB", BacklogAgents.Claude, "do it", "first", null, BacklogPriority.Normal, null, null, null));
        if (added.Item is null) return Task.FromResult<Reply?>(Reply.Fault("the item was refused"));
        _id = added.Item.Id;
        // It has served for a while: a young server asks the file for every item, and would not come to the refusal of a start.
        _time.Advance(TimeSpan.FromMinutes(1));
        return Task.FromResult<Reply?>(null);
    }

    private BacklogItem? Row => new BacklogStore(Db).Get(_id);

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "otherTakes":
                _other = NewOther();
                _path = "Taken";
                return Reply.Done();
            case "otherRestarts":
                _other = NewOther();
                return Reply.Done();
            case "notices":
                _old.Backlog.GiveUp();
                _path = "Noticed";
                return Reply.Done();
            case "oldGoes":
                _oldGone = true;
                _path = "Gone";
                return Reply.Done();
            case "oldBegins":
                _old.MayStart = true;
                _old.Tick = _old.Backlog.TickAsync(CancellationToken.None);
                return _old.Held is null ? Reply.Fault("no start is under way") : Reply.Done();
            case "oldOpens" or "oldWithdraws" or "oldPutsBack":
                if (r.Action == "oldPutsBack") _old.Backlog.SetPaused(null, true);
                _old.Held!.SetResult();
                await _old.Tick.WaitAsync(Bound);
                _old.MayStart = false;
                if (r.Action == "oldPutsBack") _old.Backlog.SetPaused(null, false);
                return Reply.Done();
            case "oldIsRefused" or "oldStartsNothing":
                _old.Holds = false;
                await _old.TickAsync(mayStart: true);
                _old.Holds = true;
                return Reply.Done();
            case "oldEnds":
                _old.EndAgent();
                return Reply.Done();
            case "otherStarts":
                await _other!.TickAsync(mayStart: true);
                return Reply.Done();
            case "otherEnds":
                _other!.EndAgent();
                return Reply.Done();
            case "otherLooks":
                await _other!.TickAsync(mayStart: true); // while it is young it asks for what the first one started since
                _time.Advance(TimeSpan.FromMinutes(1));
                await _other!.TickAsync(mayStart: true);
                return Reply.Done();
            case "cutOff":
                // One look to learn of a start made after it read the file, one to find that its server has gone.
                await _other!.TickAsync(mayStart: false);
                await _other!.TickAsync(mayStart: false);
                return Reply.Done();
            case "interrupted":
                // The same, and then the grace, which counts from when it finds the process gone.
                await _other!.TickAsync(mayStart: false);
                await _other!.TickAsync(mayStart: false);
                _time.Advance(TimeSpan.FromMinutes(1));
                await _other.TickAsync(mayStart: false);
                return Reply.Done();
            case "noted":
                _other!.Backlog.Store.Put(_other.Backlog.Store.Get(_id)! with { Title = "noted" });
                _noted = true;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private Server NewOther() => new(this, $"other-{++_others}", OtherProcess);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Path" => _path,
        "OldAgent" => AgentOf(_old, _oldGone),
        "OtherAgent" => _other is null ? "None" : AgentOf(_other, gone: false),
        "Row" => Row switch
        {
            null => "Gone",
            { State: BacklogStates.Queued } => "Queued",
            { State: BacklogStates.Starting, DaemonInstanceId: "old" } => "OldStarts",
            { State: BacklogStates.Running, DaemonInstanceId: "old" } => "OldRuns",
            { State: BacklogStates.Running } => "OtherRuns",
            { State: BacklogStates.Finished } => "Ended",
            var other => $"Other({other.State})",
        },
        "Title" => !_noted ? "First" : Row?.Title == "noted" ? "Noted" : "Lost",
        _ => $"no observation for {machine}",
    }));

    private static string AgentOf(Server server, bool gone) => server switch
    {
        { Opened.Count: > 1 } => $"Opened({server.Opened.Count})",
        { Live.Count: 1 } => gone ? "Killed" : "Works",
        { Opened.Count: 1 } => "Ended",
        { Held: not null } when !gone => "Preparing",
        _ => "None",
    };

    public void Dispose()
    {
        // Neither service is ended: a start may still be held, and nothing of it may be written any more.
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
