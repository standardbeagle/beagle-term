using System.Text.Json.Nodes;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Jobs;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/job-life.kdl over the real keeper, its store and the handlers' file work, in real folders and on a test clock.
///
/// Bindings: starts, startsOnAFullDisk = <see cref="JobKeeper.Open"/>, for the full disk with a store that cannot write; the endings =
/// <see cref="JobKeeper.Ended"/> with the operation as the store of operations ends it, and tman's word for its limits; isTakenBack =
/// <see cref="JobKeeper.TakenBackAsync"/>; serverRestarts = a new keeper on the same disk, which takes a running job over and goes on with an open
/// handler; isLost = the same, and the operation said to be cut off; repaired = <see cref="JobKeeper.RepairedAsync"/>.
/// Observed: the record on disk, the folder, and the files of the result.
/// </summary>
sealed class JobLifeDriver : IScenarioDriver
{
    public const string Fixture = "one-job";
    private const string Id = "p-1";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sw-job-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JobStore _store;
    private readonly LifetimeStore _lifetimes;
    private FakeTimeProvider _time = null!;
    private JobKeeper _keeper = null!;
    private Task _handler = Task.CompletedTask;
    private string? _folder;
    private bool _held;

    public JobLifeDriver()
    {
        Directory.CreateDirectory(Cwd);
        Directory.CreateDirectory(Path.Combine(_root, "tmp"));
        _store = new JobStore(Path.Combine(_root, "jobs"));
        _lifetimes = new LifetimeStore(Path.Combine(_root, "lifetimes"));
        NewServer();
    }

    private string Cwd => Path.Combine(_root, "work");

    private void NewServer()
    {
        _time = new FakeTimeProvider(DateTimeOffset.UtcNow); // the one before stands still from here on, as a dead server does
        _keeper = KeeperOf(_store);
    }

    private JobKeeper KeeperOf(JobStore store) => new(store, _lifetimes, _time)
    {
        Temporary = Path.Combine(_root, "tmp"),
        FreeBytes = static _ => null,
        BeforeTry = _ => { if (_held) throw new JobOutputException("something holds it"); },
    };

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose() => TempFolder.Delete(_root);

    private JobRecord Open(JobKeeper keeper, string? tmanRun = null) => keeper.Open(Id, "make", Cwd, new JobDeclaration(["result.txt"], []), tmanRun);

    private async Task<Reply> EndAsync(string state = OperationStore.States.Exited, int? exit = 1, bool neverRan = false, OperationStore.Cut? cut = null)
    {
        await _keeper.Ended(new OperationStore.Operation
        {
            Id = OperationStore.IdForProcess(Id), Kind = "process", ResourceId = Id, SessionManagerId = "sm", Command = "make", Launched = true,
            State = state, ExitCode = exit, Tail = "the end of its screen", NeverRan = neverRan, Cut = cut,
        }).WaitAsync(Bound);
        return Reply.Done();
    }

    /// <summary>tman has on record why it ended the run.</summary>
    private Task<Reply> LimitAsync(string cause)
    {
        _keeper.TakeOver(_keeper.Find(Id)! with { TmanRun = "run" });
        _keeper.TmanOutcome = (_, _) => Task.FromResult<RunOutcome?>(new RunOutcome(RunOutcome.InfraFailed, cause));
        return EndAsync();
    }

    /// <summary>Lets time go by until the handler has come that far.</summary>
    private async Task<Reply> PassUntilAsync(Func<bool> reached)
    {
        for (var until = DateTime.UtcNow + Bound; !reached(); await Task.Delay(2))
        {
            if (DateTime.UtcNow > until) return Reply.Fault("the handler did not come that far");
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "starts":
                _folder = Open(_keeper).Folder;
                File.WriteAllText(Path.Combine(_folder, "result.txt"), "wanted");
                File.WriteAllText(Path.Combine(_folder, "junk.bin"), "nobody asked for it");
                return Reply.Done();
            case "startsOnAFullDisk":
                var file = Path.Combine(_root, "full");
                File.WriteAllText(file, "");
                try { Open(KeeperOf(new JobStore(file))); }
                catch (IOException) { return Reply.Done(); }
                return Reply.Fault("it was started, though nothing could be recorded");
            case "passes": return await EndAsync(exit: 0);
            case "fails": return await EndAsync();
            case "crashes": return await EndAsync(exit: 139);
            case "timesOut": return await LimitAsync("limit-max-time");
            case "runsOutOfMemory": return await LimitAsync("limit-mem");
            case "isKilled": return await EndAsync(exit: 137);
            case "couldNotStart": return await EndAsync(exit: null, neverRan: true);
            case "fillsTheDisk":
                _keeper.FreeBytes = static _ => 0;
                return await EndAsync();
            case "isCancelled": return await EndAsync(OperationStore.States.Cancelled, null);
            case "isTakenBack":
                await _keeper.TakenBackAsync(Id).WaitAsync(Bound);
                return Reply.Done();
            case "isLost":
                NewServer();
                return await EndAsync(OperationStore.States.CutOff, null, cut: new OperationStore.Cut("stop", "not-run-again", DateTimeOffset.UtcNow, ""));
            case "endsWhileHeld":
                _held = true;
                _handler = _keeper.Ended(new OperationStore.Operation
                {
                    Id = OperationStore.IdForProcess(Id), Kind = "process", ResourceId = Id, SessionManagerId = "sm", Command = "make", Launched = true,
                    State = OperationStore.States.Exited, ExitCode = 1, Tail = "the end of its screen",
                });
                // The first try is at once, and no time goes by after it.
                for (var until = DateTime.UtcNow + Bound; _store.Read(Id) is not { Tries: 1 }; await Task.Delay(2))
                    if (DateTime.UtcNow > until) return Reply.Fault("the handler was not tried");
                return Reply.Done();
            case "serverRestarts":
                NewServer();
                var job = _keeper.Find(Id)!;
                if (job.Phase == JobPhase.Running) _keeper.TakeOver(job);
                else _handler = _keeper.GoOn(job);
                return Reply.Done();
            case "isLetGo":
                _held = false;
                return await PassUntilAsync(() => _handler.IsCompleted);
            case "staysHeld": return await PassUntilAsync(() => _handler.IsCompleted);
            case "repaired":
                _held = false;
                return await _keeper.RepairedAsync(Id).WaitAsync(Bound) == true ? Reply.Done() : Reply.Fault("it was not cleared");
            case "repairedTooEarly":
                return await _keeper.RepairedAsync(Id).WaitAsync(Bound) == false ? Reply.Done() : Reply.Fault("the output of a job that runs was cleared");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        // From the disk, as the next server would find it.
        var job = _store.Read(Id);
        var there = _folder is not null && Directory.Exists(_folder);
        var state = job switch
        {
            null when there => "Left",
            null => _folder is null ? "None" : "Gone",
            { Phase: JobPhase.Running } => there ? "Running" : "RunningWithoutAFolder",
            { Phase: JobPhase.Ending } => "Ending",
            { Phase: JobPhase.Stuck } => job.Problem is null ? "StuckUnsaid" : "Stuck",
            _ => IsKept(job) ? "Kept" : "KeptWrongly",
        };
        return Task.FromResult(Reply.Ok(state, new Dictionary<string, JsonNode?>
        {
            ["ending"] = job?.Ending is { } ending ? JobEndings.Wire(ending) : "none",
            ["handler"] = job?.Phase switch { JobPhase.Ending => "open", JobPhase.Settled => "done", JobPhase.Stuck => "failed", _ => "none" },
            ["folder"] = there ? "there" : "none",
        }));
    }

    /// <summary>What was declared is there with its text, and of the rest only the end of the screen, for one that failed.</summary>
    private bool IsKept(JobRecord job)
    {
        var kept = _store.KeptOf(Id);
        var files = Directory.Exists(kept) ? Directory.EnumerateFiles(kept, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(kept, f).Replace('\\', '/')).Order().ToList() : [];
        List<string> wanted = job.Ending == JobEnding.Passed || job.State == OperationStore.States.CutOff && !files.Contains("screen.txt") ? ["tmp/result.txt"] : ["screen.txt", "tmp/result.txt"];
        return files.SequenceEqual(wanted) && File.ReadAllText(Path.Combine(kept, "tmp", "result.txt")) == "wanted";
    }
}
