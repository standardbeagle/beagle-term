using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/branch-lifecycle.kdl against a BacklogService and its BranchLedger over a real repository with a remote. The agents are the
/// driver's: they commit, push and end; what GitHub says is the driver's too. After every step the service looks at the branches once.
///
/// Bindings:
///   agentExits             BacklogService.OnExited, for branch two with no exit code, as after a crash
///   proposes               git push, an open request, OnExited
///   dayPasses, requestLeft the test clock moves on 25 hours
///   requestClosed          the request is open no more, and 25 hours
///   requestMerged          a squash onto the branch it goes into (main, or trial for branch two), from another clone
///   mergedShort            a commit that is not pushed, then the same
///   settles                a tick in which only this branch's settling item may start; without one waiting, "Merge it" first
///   dropped                BranchLedger.DropAsync
///   itemRemoved            what backlog.remove and backlog.clear ask first (WorkLeftAsync), and ClearEnded with its answer
///   allStarts, allExits    BacklogService.SettleBranches and a tick; OnExited
///   startsAtOnce, isHeld, starts   BacklogService.Add and a tick
/// Observed: git's branches and worktrees, the remote's, the files of main and trial, the drop's bundle, and the service's items and their waits.
/// </summary>
sealed class BranchLifecycleDriver : IScenarioDriver
{
    public const string Fixture = "two-branches-of-one-project";
    private const string Project = "folder:/app";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sw-branch-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly BranchLedger _ledger;
    private readonly BranchDrops _drops;
    private readonly BacklogService _backlog;
    private readonly Dictionary<string, BacklogItem> _items = [];
    private readonly Dictionary<string, GitHubPullRequest> _open = [];
    private readonly List<GitHubMergedPullRequest> _merged = [];
    /// <summary>All that was committed on each branch.</summary>
    private readonly Dictionary<string, string> _work = [];
    /// <summary>Branches whose request nobody touches any more.</summary>
    private readonly HashSet<string> _quiet = [];
    private readonly HashSet<string> _live = [];
    /// <summary>The item that may start in this tick; the others could not just now, and try again.</summary>
    private string? _turn;
    private string? _next;
    /// <summary>The item that settles all branches.</summary>
    private string? _all;
    private bool _over;

    public BranchLifecycleDriver()
    {
        Directory.CreateDirectory(_root);
        _drops = new BranchDrops(Path.Combine(_root, "drops"), _time);
        var main = new BacklogMain(_time);
        _ledger = new BranchLedger(main, _drops, _time)
        {
            FoldersOf = _ => [Checkout],
            RequestsOf = (_, _) => Task.FromResult<GitHubWork?>(new GitHubWork(GitHubWorkStates.Ok, PullRequestsTotal: _open.Count, DefaultBranch: "main") { PullRequests = [.. _open.Values], Merged = [.. _merged] }),
            WorkersOf = (_, b) => WorkersIn(b.Worktree) with { LastAt = _backlog!.LastWorkOn(b.Name) },
        };
        _backlog = new BacklogService(new BacklogStore(null), _time, maxRunning: 6)
        {
            NudgeOnChange = false, InstanceId = "statewalk", ProjectRoot = _ => Checkout, IsLive = _live.Contains,
            // Somebody is in the checkout, so that each item gets a worktree and a branch.
            AgentFolders = () => [Checkout],
            Worktrees = new GitBacklogWorktrees { Main = main }, Main = main, Branches = _ledger, FollowedProjects = () => [(Project, "app")],
        };
        _backlog.Start = (item, _, _, _) =>
        {
            if (item.Id != _turn) return Task.FromResult(new BacklogStartResult(null, "another goes first", RetryIn: TimeSpan.FromSeconds(1)));
            _live.Add("p-" + item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        };
    }

    private string Checkout => Path.Combine(_root, "app");
    private string Remote => Path.Combine(_root, "remote.git");
    private string Elsewhere => Path.Combine(_root, "elsewhere");

    /// <summary>The branch that a branch's requests go into.</summary>
    private static string Into(string instance) => instance == "two" ? "trial" : "main";

    private BranchWorkers WorkersIn(string? folder)
    {
        List<string> there = [.. _backlog.List().Where(i => i.IsActive && i.RanIn is not null && i.RanIn == folder).Select(i => i.ProcessId).OfType<string>().Where(_live.Contains)];
        return there.Count > 0 ? new(there, true, null) : BranchWorkers.None;
    }

    /// <summary>A commit is made at the test clock's time: after a day has passed, one of now would be a day old.</summary>
    private Task<ProcessRunner.BoundedResult> Run(string dir, params string[] args) =>
        ProcessRunner.RunCappedAsync("git", ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args],
            CancellationToken.None, new ProcessRunner.Options
            {
                Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true,
                Environment = new Dictionary<string, string> { ["GIT_COMMITTER_DATE"] = $"@{_time.GetUtcNow().ToUnixTimeSeconds()} +0000" },
            });

    private async Task<string> Git(string dir, params string[] args) =>
        await Run(dir, args) is { ExitCode: 0 } r ? r.Stdout.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)} failed");

    private async Task<bool> Has(string dir, string what) => (await Run(dir, "rev-parse", "--verify", "--quiet", what)).ExitCode == 0;

    public async Task<Reply?> StartAsync()
    {
        await Git(_root, "init", "-q", "--bare", "-b", "main", Remote);
        await Git(_root, "clone", "-q", Remote, Checkout);
        await Git(Checkout, "checkout", "-q", "-B", "main");
        await Git(Checkout, "commit", "-q", "--allow-empty", "-m", "first");
        await Git(Checkout, "push", "-q", "-u", "origin", "main", "main:trial");
        await Git(_root, "clone", "-q", Remote, Elsewhere);
        foreach (var name in new[] { "one", "two" })
        {
            var id = Queue(name);
            await TickAsync(id);
            var item = _items[name] = _backlog.Store.Get(id)!;
            if (item is not { State: BacklogStates.Running, Worktree: { } tree }) return Reply.Fault($"the fixture's item {name} did not start in a worktree: {item.Reason}");
            await File.WriteAllTextAsync(Path.Combine(tree.Path, name + ".txt"), _work[name] = name);
            await Git(tree.Path, "add", name + ".txt");
            await Git(tree.Path, "commit", "-q", "-m", name);
        }
        await LookAsync();
        return null;
    }

    private string Queue(string title) => _backlog.Add(new BacklogService.AddRequest(Project, "app", BacklogAgents.Claude, "do it", title, null,
        BacklogPriority.Normal, null, null, null)).Item!.Id;

    private async Task TickAsync(string id)
    {
        _time.Advance(TimeSpan.FromSeconds(2));
        _turn = id;
        await _backlog.TickAsync(CancellationToken.None);
        _turn = null;
    }

    private async Task LookAsync()
    {
        // Past the time main is fetched again.
        _time.Advance(TimeSpan.FromMinutes(2));
        foreach (var branch in _open.Keys.Where(b => !_quiet.Contains(b)).ToList())
            _open[branch] = _open[branch] with { UpdatedAt = _time.GetUtcNow().ToUnixTimeMilliseconds() };
        await _backlog.FollowBranchesAsync(CancellationToken.None);
    }

    private BacklogItem? SettlerOf(string branch, bool active) =>
        _backlog.List().FirstOrDefault(i => i.Settles?.Branch == branch && (active ? i.IsActive : i.IsWaiting));

    private void End(string processId, int? code)
    {
        _live.Remove(processId);
        _backlog.OnExited(processId, code);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        if (r.Machine == "Next") return await NextAsync(r.Action!);
        if (r.Machine == "All") return await AllAsync(r.Action!);
        var item = _items[r.Instance!];
        var tree = item.Worktree!;
        switch (r.Action)
        {
            case "agentExits": End(item.ProcessId!, r.Instance == "two" ? null : 0); break;
            case "proposes":
                await Git(tree.Path, "push", "-q", "origin", tree.Branch);
                _quiet.Remove(tree.Branch);
                _open[tree.Branch] = new GitHubPullRequest(1, r.Instance, "https://example.com/pr", null, false, 0, 0, tree.Branch, "", false, "yes", null, [],
                    new GitHubChecks("passed", 1, 0, 0, 0, 0, [], []), null, []) { Base = Into(r.Instance!) };
                End(SettlerOf(tree.Branch, active: true)?.ProcessId ?? item.ProcessId!, 0);
                break;
            case "dayPasses": _time.Advance(TimeSpan.FromHours(25)); break;
            case "requestLeft": _quiet.Add(tree.Branch); _time.Advance(TimeSpan.FromHours(25)); break;
            case "requestClosed": _open.Remove(tree.Branch); _time.Advance(TimeSpan.FromHours(25)); break;
            case "mergedShort":
                await File.WriteAllTextAsync(Path.Combine(tree.Path, r.Instance + ".txt"), _work[r.Instance!] += "\nmore");
                await Git(tree.Path, "commit", "-q", "-a", "-m", "more");
                goto case "requestMerged";
            case "requestMerged":
                var into = Into(r.Instance!);
                await Git(Elsewhere, "fetch", "-q", "origin", into);
                await Git(Elsewhere, "checkout", "-q", "--detach", "FETCH_HEAD");
                await Git(Elsewhere, "fetch", "-q", "origin", tree.Branch);
                var head = await Git(Elsewhere, "rev-parse", "FETCH_HEAD");
                await Git(Elsewhere, "merge", "-q", "--squash", "-X", "theirs", "FETCH_HEAD");
                // With a change made on the way, so that the files don't tell.
                await File.WriteAllTextAsync(Path.Combine(Elsewhere, r.Instance + ".md"), head);
                await Git(Elsewhere, "add", r.Instance + ".md");
                await Git(Elsewhere, "commit", "-q", "-m", $"{r.Instance} (#1)");
                await Git(Elsewhere, "push", "-q", "origin", "HEAD:refs/heads/" + into);
                _merged.Add(new(1, r.Instance!, tree.Branch, null, 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), false) { Base = into, HeadCommit = head });
                _open.Remove(tree.Branch);
                break;
            case "settles":
                if (SettlerOf(tree.Branch, active: false) is null)
                    _backlog.SettleBranch(Project, "app", _ledger.Last(Project)!.Leftovers.Single(b => b.Facts.Name == tree.Branch), byUser: true);
                await TickAsync(SettlerOf(tree.Branch, active: false)!.Id);
                break;
            case "settlerExits": End(SettlerOf(tree.Branch, active: true)!.ProcessId!, 0); break;
            case "dropped":
                var (outcome, _) = await _ledger.DropAsync(Project, tree.Branch, await Git(tree.Path, "rev-parse", "HEAD"), "not needed", "the user", null, CancellationToken.None);
                if (outcome != BranchLedger.DropOutcome.Done) return Reply.Fault($"the drop came to {outcome}");
                break;
            case "itemRemoved":
                var left = await _backlog.WorkLeftAsync([_backlog.Store.Get(item.Id)!], CancellationToken.None);
                if (!left.TryGetValue(item.Id, out var why) || !why.Contains(tree.Branch)) return Reply.Fault("nothing says that the item's work is not merged");
                _backlog.ClearEnded(Project, left.Keys.ToHashSet());
                if (_backlog.Store.Get(item.Id) is null) return Reply.Fault("the item was cleared");
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        await _backlog.CleanupsSettled();
        await LookAsync();
        return Reply.Done();
    }

    private async Task<Reply> NextAsync(string action)
    {
        if (action is "startsAtOnce" or "isHeld") _next = Queue("next");
        else if (action != "starts") return Reply.Unsupported($"no binding for Next.{action}");
        _over = _ledger.Last(Project)!.Leftovers.Any();
        await TickAsync(_next!);
        return Reply.Done();
    }

    private async Task<Reply> AllAsync(string action)
    {
        switch (action)
        {
            case "allStarts":
                _all = _backlog.SettleBranches(Project, "app").Item!.Id;
                await TickAsync(_all);
                break;
            case "allExits": End(_backlog.Store.Get(_all!)!.ProcessId!, 0); break;
            default: return Reply.Unsupported($"no binding for All.{action}");
        }
        await _backlog.CleanupsSettled();
        await LookAsync();
        return Reply.Done();
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "All")
        {
            if (_all is null) return Reply.Ok("None");
            // Cleared with the ended ones: it left no work of its own.
            if (_backlog.Store.Get(_all) is not { } all) return Reply.Ok("Ended");
            if (all.IsWaiting) return _backlog.WaitOf(all).Item1 == BacklogWaits.Leftovers ? Reply.Ok("Held") : Reply.Fault($"it did not start: {all.Reason}");
            if (!all.IsActive) return Reply.Ok("Ended");
            if (all.Worktree is null) return Reply.Fault("it has no worktree of its own");
            return Reply.Ok(_backlog.List().Any(i => i.Settles is not null && i.IsWaiting) ? "Doubled" : "Working");
        }
        if (machine == "Next")
        {
            if (_next is null) return Reply.Ok("None");
            var next = _backlog.Store.Get(_next)!;
            if (next.State == BacklogStates.Running) return Reply.Ok(_over ? "Over" : "Started");
            var (wait, text) = _backlog.WaitOf(next);
            var named = _ledger.Last(Project)!.Leftovers.Any(b => text?.Contains(b.Facts.Name) == true);
            return wait == BacklogWaits.Leftovers && !named ? Reply.Fault("it waits for leftovers and names none") : Reply.Ok("Held");
        }
        var tree = _items[instance].Worktree!;
        if (_ledger.Last(Project)!.Branches.FirstOrDefault(b => b.Facts.Name == tree.Branch) is { } there)
            return Reply.Ok(_merged.Any(m => m.HeadCommit == there.Facts.Tip) && !_open.ContainsKey(tree.Branch) ? "Asked" : there.Standing switch
            {
                BranchStanding.AtWork when SettlerOf(tree.Branch, active: true) is not null => "Settling",
                BranchStanding.AtWork => _live.Contains(_items[instance].ProcessId!) ? "Working" : "Resting",
                var other => other.ToString(),
            });
        if (Directory.Exists(tree.Path) || await Has(Checkout, "refs/heads/" + tree.Branch) || await Has(Remote, "refs/heads/" + tree.Branch))
            return Reply.Fault("the branch is still there, and is not listed");
        // First: of a dropped one an earlier part may have been merged.
        return _drops.List().FirstOrDefault(d => d.Branch == tree.Branch) is { } drop
            && (await Git(Checkout, "bundle", "list-heads", _drops.BundleFor(drop.Id))).StartsWith(drop.Tip, StringComparison.Ordinal)
            ? Reply.Ok("Dropped") : Reply.Ok(await Run(Remote, "show", $"{Into(instance)}:{instance}.txt") is { ExitCode: 0 } onIt && onIt.Stdout.Trim() == _work[instance] ? "Merged" : "Lost");
    }

    public void Dispose()
    {
        _backlog.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
