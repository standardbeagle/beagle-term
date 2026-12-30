using BeagleTerm.SessionServer.Backlog;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-handover.kdl against two real BacklogService objects on one backlog.db, each with a store of its own. The driver makes the
/// calls SessionServer makes (HandoverRequests.cs and LiveUpgrade.cs), in that order.
///
/// Bindings:
///   stop, too-slow         BacklogService.FreezeAsync; a start that takes too long has it end with false
///   read-…                 the freeze has ended and SaveAll worked: the successor's service reads the file, and Hold
///   adopt                  Flush and HoldWrites, the successor's ResumeAfterHandover, and LetGo
///   not-saved              the same calls up to the one that says no, then the first daemon's ResumeAfterHandover
///   give-up                the first daemon's ResumeAfterHandover, once its file was let go when the successor had read it
///   begin, held-back…, start-there      BacklogService.TickAsync
///   change…, write         BacklogService.UpdateLease on a second item, which waits in a paused project, with the disk full; Flush
/// A start of the first daemon is held where its terminal is asked for. Observed: whether each service is stopped, the item in each one's
/// store, and the file against the store of the one that serves. The driver's own: the terminals that were opened.
/// </summary>
sealed class BacklogHandoverDriver : IScenarioDriver
{
    public const string Fixture = "a-queued-backlog-item";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly string _root;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly HashSet<string> _live = [];
    private readonly BacklogService _donor;
    private BacklogService? _successor;
    private bool _moved;
    private TaskCompletionSource _asked = NewSignal();
    private TaskCompletionSource? _spawn;
    private Task _tick = Task.CompletedTask;
    private Task<bool>? _freeze;
    private string _id = "", _other = "", _note = "";
    private int _opened, _changes;

    public BacklogHandoverDriver(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        _donor = NewService("donor", _live.Contains);
        _donor.Start = async (_, _, _, _) =>
        {
            _spawn = NewSignal();
            _asked.TrySetResult();
            await _spawn.Task;
            return Open();
        };
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string Db => Path.Combine(_root, "backlog.db");

    private BacklogService NewService(string instance, Func<string, bool> isLive) => new(new BacklogStore(Db), _time, maxRunning: 1)
    {
        NudgeOnChange = false,
        InstanceId = instance,
        Host = "box",
        ProjectRoot = _ => _root,
        IsLive = isLive,
    };

    private BacklogStartResult Open()
    {
        var pid = "p-" + ++_opened;
        _live.Add(pid);
        return BacklogStartResult.Started(pid);
    }

    public Task<Reply?> StartAsync()
    {
        _donor.SetPaused("notes", true);
        _id = Add("web");
        _other = Add("notes");
        return Task.FromResult<Reply?>(null);
    }

    private string Add(string project) =>
        _donor.Add(new BacklogService.AddRequest(project, project, BacklogAgents.Claude, "do it", project, null, BacklogPriority.Normal, null, null, null)).Item!.Id;

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "stop": _freeze = _donor.FreezeAsync(TimeSpan.FromMinutes(5)); break;
            case "too-slow":
                if (await _donor.FreezeAsync(TimeSpan.FromMilliseconds(20)).WaitAsync(Bound)) return Reply.Refused("frozen", "the freeze did not wait for the start under way");
                break;
            case "read-queued" or "read-running": await HandTheFileOverAsync(); break;
            case "adopt": Adopt(); break;
            case "not-saved":
                if (_successor is null) await HandTheFileOverAsync(); else Adopt();
                break;
            case "give-up":
                await _freeze!.WaitAsync(Bound);
                if (_successor is not null) _donor.Store.HoldWrites();
                GoOn();
                break;
            case "begin" or "held-back":
                _asked = NewSignal();
                _tick = _donor.TickAsync(CancellationToken.None);
                await Task.WhenAny(_asked.Task, _tick).WaitAsync(Bound);
                break;
            case "started":
                _spawn!.SetResult();
                _spawn = null;
                await _tick.WaitAsync(Bound);
                break;
            case "held-back-there":
                _time.Advance(TimeSpan.FromMinutes(1)); // past the grace in which it would wait for a terminal
                await _successor!.TickAsync(CancellationToken.None).WaitAsync(Bound);
                break;
            case "start-there" or "start-again": await _successor!.TickAsync(CancellationToken.None).WaitAsync(Bound); break;
            case "change":
                FullDisk.Begin(Db);
                _note = Change();
                break;
            case "change-late" or "write-late": Change(); break;
            case "write":
                FullDisk.End(Db);
                if (!_donor.Store.Flush()) return Reply.Refused("not-written", _donor.Store.SaveError);
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        return Reply.Done();
    }

    private async Task HandTheFileOverAsync()
    {
        // A start under way holds the freeze up for as long as it lasts, however long one looks.
        if (await Task.WhenAny(_freeze!, Task.Delay(_spawn is null ? Bound : SeamControl.Settle)) != _freeze) return;
        if (!await _freeze || !_donor.Store.SaveAll())
        {
            GoOn();
            return;
        }
        _successor = NewService("successor", pid => _moved && _live.Contains(pid));
        _successor.Start = (_, _, _, _) => Task.FromResult(Open());
        _successor.Hold();
    }

    private void Adopt()
    {
        if (!_donor.Store.Flush() || !_donor.Store.HoldWrites())
        {
            GoOn();
            return;
        }
        _moved = true;
        _successor!.ResumeAfterHandover();
        _donor.Store.LetGo();
    }

    private void GoOn()
    {
        _successor?.Dispose();
        _successor = null;
        _donor.ResumeAfterHandover();
    }

    private string Change()
    {
        var note = "change " + ++_changes;
        _donor.UpdateLease(_other, _ => new BacklogLease("box", null, null, 600, _time.GetUtcNow().UtcDateTime, null, BacklogLease.Released, note));
        return note;
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Handover" => _successor is { IsServing: true } ? "Adopted" : !_donor.IsFrozen ? "Serving" : _successor is null ? "Stopping" : "Read",
        "Item" => StateIn(_donor),
        "View" => _successor is null ? "Unread" : StateIn(_successor),
        "Terminal" => _opened switch { 0 => "None", 1 => "One", _ => "Two" },
        "File" => FileState(),
        _ => $"no observation for {machine}",
    }));

    private string StateIn(BacklogService service) => service.Store.Get(_id)?.State switch
    {
        BacklogStates.Queued => "Queued",
        BacklogStates.Starting => "Starting",
        BacklogStates.Running => "Running",
        var other => $"Other({other})",
    };

    private string FileState()
    {
        var file = new BacklogStore(Db);
        if (_successor is not { IsServing: true } server) return Same(file, _donor.Store) ? "Written" : "Behind";
        if (!Same(file, server.Store)) return "Overwritten";
        return (file.Get(_other)?.Lease?.Note ?? "") == _note ? "Written" : "Behind";
    }

    private bool Same(BacklogStore a, BacklogStore b) => new[] { _id, _other }.All(id => a.Get(id) is { } x && b.Get(id) is { } y
        && (x.State, x.ProcessId, x.DaemonInstanceId, x.Lease?.Note) == (y.State, y.ProcessId, y.DaemonInstanceId, y.Lease?.Note));

    public void Dispose()
    {
        // The services are not ended: a start may still be held, and nothing of it may be written any more.
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
