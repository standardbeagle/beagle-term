using BeagleTerm.SessionServer.Backlog;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-start.kdl against a real BacklogService on a backlog.db. The machine's room and the terminals are this driver.
///
/// Bindings:
///   take                          BacklogService.TickAsync, held where it books room
///   open, not-recorded            room is there; the start goes on to where it asks for its terminal, or back
///   no-room                       the wait for room is over, as many times in a row as a failed start would be tried
///   opened…, no-terminal…, unsure…       what comes of the terminal it asked for
///   exit…                         BacklogService.OnExited
///   killed-…                      the service is not called again, and a new one reads the file
///   found…, not-found…            a tick of the new one, with the terminal in its hands or after the grace
///   retry…                        BacklogService.Retry
///   save-fails, saves-again, …-saved     a full disk; room on it again, and a tick unless one is under way
/// Observed: the item in the store and in the file. The driver's own, for they are outside the product: the disk, the terminal, and whether an
/// agent has worked in it since the user last started the item. A terminal asked for beside such an agent shows as Second.
/// </summary>
sealed class BacklogStartDriver : IScenarioDriver, IBacklogCapacity
{
    public const string Fixture = "a-start-and-a-disk";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly string _root;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private BacklogService _daemon;
    private int _daemons;
    private bool _mayStart, _full, _begun, _inHand;
    private string _terminal = "None";
    private string? _process;
    private string _id = "";
    private Task _tick = Task.CompletedTask;
    /// <summary>Set when the start under way comes to the driver, which then holds it: for its room, or for its terminal.</summary>
    private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool>? _room;
    private TaskCompletionSource<BacklogStartResult>? _spawn;

    public BacklogStartDriver(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        _daemon = NewDaemon();
    }

    private string Db => Path.Combine(_root, "backlog.db");

    private BacklogService NewDaemon()
    {
        var instance = "daemon-" + ++_daemons;
        return new BacklogService(new BacklogStore(Db) { InstanceId = instance }, _time, maxRunning: 1)
        {
            NudgeOnChange = false,
            InstanceId = instance,
            Host = "box",
            ProjectRoot = _ => _root,
            Capacity = this,
            HasSession = () => _mayStart,
            IsLive = pid => _inHand && _terminal == "Live" && pid == _process,
            Start = (item, _, _, _) =>
            {
                if (_begun) _terminal = "Second";
                _process = item.ProcessId;
                _spawn = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _reached.TrySetResult();
                return _spawn.Task;
            },
        };
    }

    public Task<Reply?> StartAsync()
    {
        _id = _daemon.Add(new BacklogService.AddRequest("web", "WEB", BacklogAgents.Claude, "do it", "one", null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        return Task.FromResult<Reply?>(null);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "save-fails":
                FullDisk.Begin(Db);
                _full = true;
                break;
            case "saves-again" or "put-back-saved" or "end-saved":
                FullDisk.End(Db);
                _full = false;
                if (_tick.IsCompleted) await LookAsync();
                break;
            case "start-saved": _daemon.Store.Flush(); break;
            case "take": await TakeAsync(); break;
            case "open" or "not-recorded": await GoOnAsync(() => _room!.SetResult(true)); break;
            case "no-room" or "no-room-again":
                await GoOnAsync(() => _room!.SetCanceled());
                for (var again = 1; again < BacklogService.MaxAttempts && !_full && Item?.State == BacklogStates.Queued; again++)
                {
                    await TakeAsync();
                    await GoOnAsync(() => _room!.SetCanceled());
                }
                break;
            case "no-terminal" or "no-terminal-unsaved": await SpawnedAsync("None", BacklogStartResult.Failed("no terminal")); break;
            case "opened": await SpawnedAsync("Live", BacklogStartResult.Started(_process!)); break;
            case "opened-and-failed": await SpawnedAsync("Live", BacklogStartResult.Failed("it failed after its terminal had opened")); break;
            case "unsure" or "unsure-unsaved": await SpawnedAsync("Unreached", BacklogStartResult.Unsure("no answer")); break;
            case "exit" or "exit-unsaved":
                _terminal = "Gone";
                _daemon.OnExited(_process!, 0);
                break;
            case "ends-unseen" or "ends-out-of-reach": _terminal = "Gone"; break;
            case "killed-before-it-opened" or "killed-with-a-terminal-on-record" or "killed-with-its-start-unsaved":
                // What it still held stays held: nothing of it may be written any more.
                (_tick, _mayStart, _inHand) = (Task.CompletedTask, false, false);
                _daemon = NewDaemon();
                break;
            case "found" or "found-after-all":
                (_terminal, _inHand) = ("Live", true);
                await LookAsync();
                break;
            case "not-found" or "not-found-unsaved":
                _time.Advance(TimeSpan.FromMinutes(1)); // past the grace in which it may still be handed over
                await LookAsync();
                break;
            case "retry" or "retry-unsure" or "retry-what-never-ran":
                if (_daemon.Retry(_id).Outcome is var retried and not BacklogService.Outcome.Done) return Reply.Fault($"the retry was refused: {retried}");
                (_terminal, _begun) = ("None", false);
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        return Reply.Done();
    }

    private async Task TakeAsync()
    {
        _time.Advance(TimeSpan.FromMinutes(10)); // past the wait after a failed start
        _mayStart = true;
        await GoOnAsync(() => _tick = _daemon.TickAsync(CancellationToken.None));
    }

    /// <summary>Lets the start go on until it comes to the driver again, or its tick is over.</summary>
    private async Task GoOnAsync(Action go)
    {
        _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        go();
        await Task.WhenAny(_reached.Task, _tick).WaitAsync(Bound);
        if (_tick.IsCompleted) _mayStart = false;
    }

    private Task SpawnedAsync(string terminal, BacklogStartResult result)
    {
        _begun = terminal != "None";
        if (_terminal != "Second") _terminal = terminal;
        _inHand = true;
        return GoOnAsync(() => _spawn!.SetResult(result));
    }

    /// <summary>A tick that starts nothing.</summary>
    private Task LookAsync() => _daemon.TickAsync(CancellationToken.None).WaitAsync(Bound);

    private BacklogItem? Item => _daemon.Store.Get(_id);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "File" => _full ? "Fails" : "Saves",
        "Record" => new BacklogStore(Db).Get(_id) switch
        {
            { State: BacklogStates.Queued } or { State: BacklogStates.Starting, ProcessId: null } => "Before",
            { State: BacklogStates.Starting or BacklogStates.Running } => "Opening",
            { State: BacklogStates.Finished or BacklogStates.Failed } => "Over",
            var other => $"Other({other?.State})",
        },
        "Work" => _begun ? "Begun" : "Fresh",
        "Terminal" => _terminal,
        "Run" => Item switch
        {
            { State: BacklogStates.Queued } => "Queued",
            { State: BacklogStates.Starting, ProcessId: null } => "Starting",
            { State: BacklogStates.Starting } => "Opening",
            { State: BacklogStates.Running } on => on.DaemonInstanceId == _daemon.InstanceId ? "Running" : "Looking",
            { State: BacklogStates.Finished or BacklogStates.Failed } => "Over",
            var other => $"Other({other?.State})",
        },
        _ => $"no observation for {machine}",
    }));

    // ---- the machine's room -----------------------------------------------------------------------------------------

    public string Name => "statewalk";
    public BacklogRoom Check(BacklogItem item) => BacklogRoom.Unlimited;

    public async Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct)
    {
        _room = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _reached.TrySetResult();
        await _room.Task;
        return null;
    }

    public void Dispose()
    {
        // The services are not ended: a start may still be held, and nothing of it may be written any more.
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
