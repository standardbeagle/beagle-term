using BeagleTerm.Capabilities;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Lifetimes;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/merged-cleanup.kdl against a BacklogService, its BranchLedger and the MergedCleanup in it, over a real repository with a remote. The
/// agent is the driver's: it commits, pushes and ends; what GitHub says and which program has a folder open is the driver's too.
///
/// Bindings:
///   merge                  a squash onto main from another clone, and GitHub's word that the request was merged
///   end, endUnsaved, endAhead, endInUse, endWithKeys   BacklogService.OnExited, after the driver left in the folder what the step names
///   discard, close         that file is deleted; the folder is open no more
///   cutEarly, cutLate      the record and the folder as WorktreeRemoval leaves them when the server is killed there
///   startAgain, timePasses a new BacklogService over the same store; 15 minutes
///   reopen                 BacklogService.ReopenAsync
///   undo                   BranchLedger.UndoAsync
/// After each step but a cut-off the service looks at the branches once.
/// Observed: git's branches and worktrees, the remote's, the files in the folder, the record and what its copy holds, and the findings.
/// </summary>
sealed class MergedCleanupDriver : IScenarioDriver
{
    public const string Fixture = "merged-item";
    private const string Project = "folder:/app";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sw-merged-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly BacklogStore _store = new(null);
    private readonly BranchDrops _drops;
    private readonly BacklogMain _main;
    private readonly List<GitHubMergedPullRequest> _merged = [];
    private readonly HashSet<string> _live = [];
    private readonly List<string> _flagged = [];
    private BranchLedger _ledger = null!;
    private BacklogService _backlog = null!;
    private BacklogItem _item = null!;
    private string _tip = "";
    private bool _held;
    private bool _cut;

    public MergedCleanupDriver()
    {
        Directory.CreateDirectory(_root);
        _drops = new BranchDrops(Path.Combine(_root, "drops"), _time);
        _main = new BacklogMain(_time);
        StartServer();
    }

    private string Checkout => Path.Combine(_root, "app");
    private string Remote => Path.Combine(_root, "remote.git");
    private string Elsewhere => Path.Combine(_root, "elsewhere");
    private string Tree => _item.Worktree!.Path;
    private string Branch => _item.Worktree!.Branch;
    private string KeyFile => Path.Combine(Tree, ".env");
    private string NoteFile => Path.Combine(Tree, "note.txt");

    private void StartServer()
    {
        var merged = new MergedCleanup(time: _time) { HeldOpen = _ => _held, Unproven = (path, _) => _flagged.Add(path) };
        var lifetimes = new LifetimeKeeper(new LifetimeStore(Path.Combine(_root, "records"), _time), _time) { Temporary = Path.Combine(_root, "temporary") };
        _ledger = new BranchLedger(_main, _drops, _time)
        {
            FoldersOf = _ => [Checkout], Merged = merged, Lifetimes = lifetimes,
            RequestsOf = (_, _) => Task.FromResult<GitHubWork?>(new GitHubWork(GitHubWorkStates.Ok, DefaultBranch: "main") { Merged = [.. _merged] }),
            WorkersOf = (_, _) => BranchWorkers.None,
        };
        _backlog = new BacklogService(_store, _time, maxRunning: 2)
        {
            NudgeOnChange = false, InstanceId = "statewalk", ProjectRoot = _ => Checkout, IsLive = _live.Contains, AgentFolders = () => [Checkout],
            Worktrees = new GitBacklogWorktrees { Main = _main, Merged = merged, Lifetimes = lifetimes }, Main = _main, Branches = _ledger, FollowedProjects = () => [(Project, "app")],
            Start = (item, _, _, _) =>
            {
                var pid = item.ProcessId ?? "p-" + item.Id;
                _live.Add(pid);
                return Task.FromResult(BacklogStartResult.Started(pid));
            },
        };
    }

    private Task<ProcessRunner.BoundedResult> Run(string dir, params string[] args) =>
        ProcessRunner.RunCappedAsync("git", ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args],
            CancellationToken.None, new ProcessRunner.Options
            {
                Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true,
                Environment = new Dictionary<string, string> { ["GIT_COMMITTER_DATE"] = $"@{_time.GetUtcNow().ToUnixTimeSeconds()} +0000" },
            });

    private async Task<string> Git(string dir, params string[] args) =>
        await Run(dir, args) is { ExitCode: 0 } r ? r.Stdout.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)} failed");

    private async Task<string?> At(string dir, string what) => await Run(dir, "rev-parse", "--verify", "--quiet", what) is { ExitCode: 0 } r ? r.Stdout.Trim() : null;

    public async Task<Reply?> StartAsync()
    {
        await Git(_root, "init", "-q", "--bare", "-b", "main", Remote);
        await Git(_root, "clone", "-q", Remote, Checkout);
        await Git(Checkout, "checkout", "-q", "-B", "main");
        await File.WriteAllTextAsync(Path.Combine(Checkout, ".gitignore"), ".env\nout/\n");
        await Git(Checkout, "add", ".gitignore");
        await Git(Checkout, "commit", "-q", "-m", "first");
        await Git(Checkout, "push", "-q", "-u", "origin", "main");
        await Git(_root, "clone", "-q", Remote, Elsewhere);
        var id = _backlog.Add(new BacklogService.AddRequest(Project, "app", BacklogAgents.Claude, "do it", "one", null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        await _backlog.TickAsync(CancellationToken.None);
        _item = _store.Get(id)!;
        if (_item is not { State: BacklogStates.Running, Worktree: not null }) return Reply.Fault($"the fixture's item did not start in a worktree: {_item.Reason}");
        _store.Put(_item = _item with { Conversation = "claude:" + Guid.NewGuid() });
        await CommitAsync("work");
        // What a build leaves keeps nothing.
        Directory.CreateDirectory(Path.Combine(Tree, "out"));
        await File.WriteAllTextAsync(Path.Combine(Tree, "out", "app.bin"), "x");
        await LookAsync();
        return null;
    }

    private async Task CommitAsync(string text)
    {
        await File.AppendAllTextAsync(Path.Combine(Tree, "one.txt"), text + "\n");
        await Git(Tree, "add", "one.txt");
        await Git(Tree, "commit", "-q", "-m", text);
        _tip = await Git(Tree, "rev-parse", "HEAD");
    }

    private async Task MergeAsync()
    {
        await Git(Tree, "push", "-q", "origin", Branch);
        await Git(Elsewhere, "fetch", "-q", "origin", "main");
        await Git(Elsewhere, "checkout", "-q", "--detach", "FETCH_HEAD");
        await Git(Elsewhere, "fetch", "-q", "origin", Branch);
        await Git(Elsewhere, "merge", "-q", "--squash", "-X", "theirs", "FETCH_HEAD");
        await File.AppendAllTextAsync(Path.Combine(Elsewhere, "log.md"), _tip + "\n");
        await Git(Elsewhere, "add", "log.md");
        await Git(Elsewhere, "commit", "-q", "-m", "one (#1)");
        await Git(Elsewhere, "push", "-q", "origin", "HEAD:refs/heads/main");
        _merged.Insert(0, new(1, "one", Branch, null, 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), false) { Base = "main", HeadCommit = _tip });
    }

    private async Task LookAsync()
    {
        // Past the time what was found in a folder holds.
        _time.Advance(TimeSpan.FromMinutes(15));
        await _backlog.CleanupsSettled();
        await _backlog.FollowBranchesAsync(CancellationToken.None);
        _cut = false;
    }

    private void End()
    {
        var pid = _store.Get(_item.Id)!.ProcessId!;
        _live.Remove(pid);
        _backlog.OnExited(pid, 0);
    }

    /// <summary>As <see cref="BranchLedger"/> and <see cref="WorktreeRemoval"/> go about it, up to where the server was killed.</summary>
    private async Task CutAsync(bool late)
    {
        _held = false;
        var repository = Path.Combine(Checkout, ".git");
        var id = BranchDrops.IdOf(repository, Branch, _tip, merged: true);
        _drops.MakeFolder();
        await Git(Checkout, "bundle", "create", "--quiet", _drops.BundleFor(id), "refs/heads/" + Branch, "--not", "main");
        _drops.Write(new(id, Project, repository, Branch, _tip, "merged", "BeagleTerm", _time.GetUtcNow().UtcDateTime, id + ".bundle", _tip) { Worktree = Tree, Remote = "origin" });
        Directory.Move(Tree, Tree + WorktreeRemoval.Aside);
        if (late)
        {
            File.Delete(Path.Combine(Tree + WorktreeRemoval.Aside, ".git"));
            File.Delete(Path.Combine(Tree + WorktreeRemoval.Aside, "one.txt"));
        }
        _cut = true;
        _backlog.Dispose();
        StartServer();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "merge": await MergeAsync(); break;
            case "end": End(); break;
            case "endUnsaved": await File.WriteAllTextAsync(NoteFile, "x"); End(); break;
            case "endAhead": await CommitAsync("more"); End(); break;
            case "endInUse": _held = true; End(); break;
            case "endWithKeys": await File.WriteAllTextAsync(KeyFile, "x"); End(); break;
            case "discard": File.Delete(NoteFile); File.Delete(KeyFile); break;
            case "close": _held = false; break;
            case "cutEarly": await CutAsync(late: false); return Reply.Done();
            case "cutLate": await CutAsync(late: true); return Reply.Done();
            case "startAgain": break;
            case "reopen":
                _held = false;
                if (await _backlog.ReopenAsync(_item.Id, CancellationToken.None) is not { Outcome: BacklogService.Outcome.Done } and var (outcome, _, why)) return Reply.Fault($"reopening came to {outcome}: {why}");
                break;
            case "undo":
                if (_drops.Merged() is not [var record]) return Reply.Fault("not one removal is on record");
                if (await _ledger.UndoAsync(record.Id, CancellationToken.None) is not BranchLedger.UndoOutcome.Done and var undone) return Reply.Fault($"bringing it back came to {undone}");
                break;
            case "timePasses": break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        await LookAsync();
        return Reply.Done();
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var folder = Directory.Exists(Tree);
        var aside = Directory.Exists(Tree + WorktreeRemoval.Aside);
        var (here, there) = (await At(Checkout, "refs/heads/" + Branch), await At(Remote, "refs/heads/" + Branch));
        var record = _drops.Merged().FirstOrDefault(d => d.Branch == Branch && d.Tip == _tip);
        var active = _store.Get(_item.Id)!.IsActive;
        if (aside)
            return !_cut ? Reply.Ok("Half") : here != _tip || record is not { GoneAt: null } ? Reply.Fault("the branch or the record is gone before the folder")
                : Reply.Ok(File.Exists(Path.Combine(Tree + WorktreeRemoval.Aside, ".git")) ? "SetAside" : "HalfGone");
        if (folder && here == _tip)
        {
            if (!active && there is null) return Reply.Fault("only its copy on the remote is gone");
            if (record is { BroughtBackAt: not null }) return Reply.Ok("Back");
            if (record is not null) return Reply.Fault("it is there, and on record as going");
            if (active) return Reply.Ok(_merged.Any(m => m.HeadCommit == _tip) ? "Merged" : "Running");
            if (_held) return Reply.Ok("InUse");
            if (File.Exists(KeyFile)) return _flagged.Contains(Tree) ? Reply.Ok("Keys") : Reply.Fault("that it stays for a key is not flagged");
            return File.Exists(NoteFile) ? Reply.Ok("Unsaved") : _merged.Any(m => m.HeadCommit == _tip) ? Reply.Fault("nothing keeps it, and it is there") : Reply.Ok("Ahead");
        }
        if (active) return Reply.Ok("Taken");
        if (_held) return Reply.Ok("Pulled");
        if (record is { BroughtBackAt: not null }) return Reply.Ok("GoneAgain");
        if (_merged.All(m => m.HeadCommit != _tip)) return Reply.Ok("LostWork");
        if (folder || here is not null || there is not null) return Reply.Ok("Half");
        return record is { GoneAt: not null, Bundle: not null } && (await Git(Checkout, "bundle", "list-heads", _drops.BundleFor(record.Id))).StartsWith(_tip, StringComparison.Ordinal)
            ? Reply.Ok("Gone") : Reply.Ok("Unrecorded");
    }

    public void Dispose()
    {
        _backlog.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
