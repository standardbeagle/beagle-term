using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-folder-read.kdl against a real BacklogService, with a repository, the worktree it makes for the item, and git.
///
/// Bindings:
///   turnEnds / goesOn           what is known of the agent changes, and a tick sees it
///   settles                     BacklogService.IdleGrace passes, and a tick sees it
///   tenMinutesPass              FolderReading.GoodFor passes
///   otherTerminalActs           BacklogService.Terminals has one in the folder, which did something after the reading
///   commitMoves                 git commits in the folder
///   look…                       BacklogService.WatchAsync, as the timer asks for it; git must read the folder, or must not
///   changedByHand               the file is written; nothing is told
///   letsGo / refused…           BacklogService.ReleaseFilesAsync, for the user
/// Observed: BacklogService.PhaseOfAsync, the item's changed and released files, and what is in the folder.
/// </summary>
sealed class BacklogFolderReadDriver : IScenarioDriver
{
    public const string Fixture = "an-agents-folder-between-its-turns";
    private const string TheFile = "src/a.cs";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("sw-folder-read-").FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2027-01-02T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly BacklogService _backlog;
    private BacklogAgentFacts _facts = new("working", OwnWord: true);
    private IReadOnlyList<(string, string, DateTime)> _terminals = [];
    private string _id = "", _folder = "";
    private bool _changed, _openAtRelease;
    private int _reads;

    private string Checkout => Path.Combine(_root, "app");

    public BacklogFolderReadDriver()
    {
        var main = new BacklogMain(_time);
        _backlog = new BacklogService(new BacklogStore(null), _time, maxRunning: 2, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "statewalk", ProjectRoot = _ => Checkout, IsLive = _ => true, AgentFolders = () => [Checkout],
            Worktrees = new GitBacklogWorktrees(), Main = main, FactsOf = _ => _facts, Terminals = () => _terminals,
            Branches = new BranchLedger(main, new BranchDrops(Path.Combine(_root, "drops"), _time), _time) { FoldersOf = _ => [Checkout], RequestsOf = (_, _) => Task.FromResult<GitHubWork?>(null) },
            Start = (item, _, cwd, _) =>
            {
                _folder = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
    }

    private static async Task<string> GitAsync(string folder, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git", ["-C", folder, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args],
            CancellationToken.None, new() { Timeout = Bound, NullStandardInput = true });
        return r.ExitCode == 0 ? r.Stdout.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)}: {r.Stderr}");
    }

    public async Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(Path.Combine(Checkout, "src"));
        await GitAsync(Checkout, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(Checkout, TheFile), "first\n");
        await GitAsync(Checkout, "add", ".");
        await GitAsync(Checkout, "commit", "-q", "-m", "first");
        _id = _backlog.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, "do it", "one", null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        _backlog.SetPlan(_id, new WorkPlan { Revision = 0, Summary = "x", Touches = ["src"], CheckedCommit = await GitAsync(Checkout, "rev-parse", "HEAD"), CheckedAt = DateTime.UnixEpoch, WrittenBy = WorkPlan.Client, WrittenAt = DateTime.UnixEpoch }, 0);
        for (var i = 0; i < 4 && _folder.Length == 0; i++) await TickAsync();
        if (_folder.Length == 0) return Reply.Fault("the item did not start");
        // Work that waits for its merge: with nothing to show, the item would be over at the first look.
        await File.WriteAllTextAsync(Path.Combine(_folder, "done.cs"), "done\n");
        await GitAsync(_folder, "add", "done.cs");
        await GitAsync(_folder, "commit", "-q", "-m", "work");
        await LookAsync();
        return null;
    }

    private void Note(string folder, IReadOnlyList<string> args)
    {
        if (folder == _folder && args.Contains("status")) Interlocked.Increment(ref _reads);
    }

    private Task TickAsync() => _backlog.TickAsync(CancellationToken.None).WaitAsync(Bound);
    private Task LookAsync() => _backlog.WatchAsync(CancellationToken.None, BacklogService.WorkLookEvery).WaitAsync(Bound);

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "turnEnds":
                _time.Advance(TimeSpan.FromSeconds(1));
                _facts = new("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false, IdleSince: _time.GetUtcNow().UtcDateTime);
                await TickAsync();
                break;
            case "goesOn":
                _facts = new("working", OwnWord: true);
                await TickAsync();
                break;
            case "settles":
                _time.Advance(BacklogService.IdleGrace);
                await TickAsync();
                break;
            case "tenMinutesPass":
                _time.Advance(FolderReading.GoodFor);
                break;
            case "otherTerminalActs":
                _time.Advance(BacklogService.WorkLookEvery);
                _terminals = [("p-other", _folder, _time.GetUtcNow().UtcDateTime)];
                _time.Advance(TimeSpan.FromSeconds(1));
                break;
            case "commitMoves":
                await GitAsync(_folder, "commit", "-q", "--allow-empty", "-m", "more");
                break;
            case "lookReads" or "lookFinds" or "lookLeaves":
                // A look does what the folder's phase asks for, so a step that names another kind is not one it can take.
                var phase = await _backlog.PhaseOfAsync(_id, CancellationToken.None).WaitAsync(Bound);
                if (phase != (r.Action == "lookLeaves" ? FolderPhase.Read : FolderPhase.Stale)) return Reply.Refused("another-look", $"the folder is {phase}");
                _reads = 0;
                RepositoryGit.Asked += Note;
                try { await LookAsync(); }
                finally { RepositoryGit.Asked -= Note; }
                if (_reads > 0 != (r.Action != "lookLeaves")) return Reply.Fault($"git read the folder {_reads} times");
                break;
            case "changedByHand":
                await File.WriteAllTextAsync(Path.Combine(_folder, TheFile), "changed\n");
                _changed = true;
                break;
            case "letsGo" or "refusedNew" or "refusedKnown":
                var (outcome, _, problem) = await _backlog.ReleaseFilesAsync(_id, [TheFile], null, byUser: true, CancellationToken.None).WaitAsync(Bound);
                _openAtRelease = _changed;
                // With a change there, an answer other than the model's shows in what is observed.
                if (outcome == BacklogService.Outcome.Done != (r.Action == "letsGo")) return Reply.Refused("other-answer", $"the release was answered {outcome}: {problem}");
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        return Reply.Done();
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (_backlog.Store.Get(_id) is not { } item) return Reply.Fault("the item is gone from the backlog");
        return machine switch
        {
            "Folder" => Reply.Ok((await _backlog.PhaseOfAsync(_id, CancellationToken.None).WaitAsync(Bound))?.ToString() ?? "never read"),
            "File" => Reply.Ok(!_changed ? "Clean" : item.ChangedPaths?.Contains(TheFile) == true ? "Known" : "Unread"),
            "Release" => Reply.Ok(item.ReleasedFiles is not { Count: > 0 } ? "Held" : _openAtRelease ? "ReleasedOpen" : "Released"),
            _ => Reply.Unsupported($"no observation for {machine}"),
        };
    }

    public void Dispose()
    {
        _backlog.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
