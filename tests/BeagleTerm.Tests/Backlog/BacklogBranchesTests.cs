using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// No way to end leaves an unmerged branch unseen (docs/design/backlog/DESIGN.md §11), over a real repository with a remote: an agent that
/// exits, one that is gone after a crash, a removed item, a hand-made worktree, a closed request. How it all combines is the statewalk model
/// <c>branch-lifecycle</c>.
/// </summary>
public sealed class BacklogBranchesTests : IDisposable
{
    private const string Project = "folder:/app";
    private readonly TestTempDir _temp = TestTempDir.Create("branches");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly HashSet<string> _live = [];
    private readonly List<string> _asked = [];
    private readonly List<ProjectBranches> _seen = [];
    /// <summary>What GitHub says; null: the project is not there.</summary>
    private GitHubWork? _requests;
    /// <summary>A look goes on once this is done.</summary>
    private Task _mayLook = Task.CompletedTask;
    private bool _finished;

    public void Dispose() => _temp.Dispose();

    private string Remote => Path.Combine(_temp.Path, "remote.git");
    private string Checkout => Path.Combine(_temp.Path, "app");

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private async Task<BacklogService> NewService(string? db = null)
    {
        if (!Directory.Exists(Checkout))
        {
            await Git(_temp.Path, "init", "-q", "--bare", "-b", "main", Remote);
            await Git(_temp.Path, "clone", "-q", Remote, Checkout);
            await Git(Checkout, "checkout", "-q", "-B", "main");
            await Git(Checkout, "commit", "-q", "--allow-empty", "-m", "first");
            await Git(Checkout, "push", "-q", "-u", "origin", "main");
        }
        var main = new BacklogMain(_time);
        BacklogService service = null!;
        var ledger = new BranchLedger(main, new BranchDrops(Path.Combine(_temp.Path, "drops"), _time), _time)
        {
            FoldersOf = _ => [Checkout],
            RequestsOf = async (_, ct) => { await _mayLook.WaitAsync(ct); return _requests; },
            WorkersOf = (_, b) => service.List().FirstOrDefault(i => i.IsActive && i.RanIn == b.Worktree && _live.Contains(i.ProcessId ?? "")) is { } i
                ? new([i.ProcessId!], true, i.Title) : BranchWorkers.None with { LastAt = service.LastWorkOn(b.Name) },
        };
        service = new BacklogService(new BacklogStore(db), _time, maxRunning: 6)
        {
            NudgeOnChange = false, InstanceId = "d1", ProjectRoot = _ => Checkout, IsLive = _live.Contains,
            AgentFolders = () => [Checkout], // so that each item gets a branch of its own
            Worktrees = new GitBacklogWorktrees(), Main = main, Branches = ledger, FollowedProjects = () => [(Project, "app")],
            FactsOf = pid => _live.Contains(pid) ? new BacklogAgentFacts(_finished ? "ready" : "working", OwnWord: true, TurnEnded: _finished, WakeUps: 0, Asked: false) : null,
            AskAgent = (_, text, _) => { _asked.Add(text); return Task.FromResult(true); },
            BranchesSeen = (now, _) => _seen.Add(now),
        };
        service.Start = (item, _, _, _) =>
        {
            _live.Add("p-" + item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        };
        return service;
    }

    private static string Queue(BacklogService s, string title = "work") => s.Add(new BacklogService.AddRequest(Project, "app", BacklogAgents.Claude,
        "do it", title, null, BacklogPriority.Normal, null, null, null)).Item!.Id;

    /// <summary>An item whose agent has made one commit.</summary>
    private async Task<BacklogItem> Worked(BacklogService s, string title = "work")
    {
        var id = Queue(s, title);
        await s.TickAsync(CancellationToken.None);
        var item = s.Store.Get(id)!;
        Assert.Equal(BacklogStates.Running, item.State);
        await File.WriteAllTextAsync(Path.Combine(item.Worktree!.Path, title + ".txt"), "work\n");
        await Git(item.Worktree.Path, "add", title + ".txt");
        await Git(item.Worktree.Path, "commit", "-q", "-m", title);
        return item;
    }

    private async Task End(BacklogService s, BacklogItem item, int? code = 0)
    {
        _live.Remove(item.ProcessId!);
        s.OnExited(item.ProcessId!, code);
        await s.CleanupsSettled();
    }

    private async Task<ProjectBranches> Look(BacklogService s, TimeSpan? after = null)
    {
        _time.Advance(after ?? TimeSpan.FromMinutes(2));
        return (await s.FollowBranchesAsync(Project, "app", CancellationToken.None))!;
    }

    private static readonly TimeSpan ADay = TimeSpan.FromHours(25);

    private static BacklogItem? Settler(BacklogService s) => s.List().SingleOrDefault(i => i.Settles is not null);

    [Fact]
    public async Task An_agent_that_exits_leaves_a_branch_that_holds_new_work_and_is_settled_first()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await End(s, item);
        Assert.True(Directory.Exists(item.Worktree!.Path));
        Assert.Equal(BranchStanding.AtWork, Assert.Single((await Look(s)).NotOnMain).Standing);
        Assert.Null(Settler(s));

        Assert.Equal(item.Worktree.Branch, Assert.Single((await Look(s, ADay)).Leftovers).Facts.Name);
        var next = Queue(s, "next");
        var settler = Settler(s)!;
        Assert.Equal((item.Worktree.Path, BacklogPriority.Urgent), (settler.Cwd, settler.Priority));
        var (wait, text) = s.WaitOf(s.Store.Get(next)!);
        Assert.Equal(BacklogWaits.Leftovers, wait);
        Assert.Contains(item.Worktree.Branch, text);

        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(settler.Id)!.State);
        Assert.Equal(item.Worktree.Path, s.Store.Get(settler.Id)!.RanIn);
        Assert.Equal(BacklogStates.Queued, s.Store.Get(next)!.State);

        // Somebody is on it now, so the project goes on.
        Assert.Empty((await Look(s)).Leftovers);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(next)!.State);
    }

    [Fact]
    public async Task An_agent_that_was_at_it_for_a_day_without_a_commit_has_only_just_left_it()
    {
        using var s = await NewService();
        var item = await Worked(s);
        _time.Advance(ADay);
        await End(s, item);
        Assert.Equal(BranchStanding.AtWork, Assert.Single((await Look(s)).NotOnMain).Standing);
        Assert.Single((await Look(s, ADay)).Leftovers);

        // The agent that is sent to settle it and leaves it as it is does not make it fresh again.
        await s.TickAsync(CancellationToken.None);
        var settler = Settler(s)!;
        Assert.Equal(BacklogStates.Running, settler.State);
        await End(s, settler);
        Assert.Single((await Look(s)).Leftovers);
    }

    [Fact]
    public async Task What_says_that_an_agent_was_sent_stays_as_long_as_the_branch()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await End(s, item);
        await Look(s, ADay);
        await s.TickAsync(CancellationToken.None);
        var settler = Settler(s)!;
        await End(s, settler);
        Assert.NotNull(await s.WorkLeftAsync(s.Store.Get(settler.Id)!, CancellationToken.None));
        var left = Assert.Single((await Look(s)).Leftovers).Facts;
        Assert.Equal(settler.Id, Settler(s)!.Id);
        await s.Branches!.DropAsync(Project, left.Name, left.Tip, "not needed", "the user", null, CancellationToken.None);
        Assert.Null(await s.WorkLeftAsync(s.Store.Get(settler.Id)!, CancellationToken.None));
    }

    [Fact]
    public async Task While_the_agent_that_left_a_branch_has_its_terminal_open_nobody_else_starts_there_and_it_says_so()
    {
        using var s = await NewService();
        await Worked(s);
        _finished = true;
        _time.Advance(ADay);
        var seen = await Look(s);
        s.SettleBranch(Project, "app", Assert.Single(seen.NotOnMain), byUser: true);
        await s.TickAsync(CancellationToken.None);
        var settler = s.Store.Get(Settler(s)!.Id)!;
        Assert.True(settler.IsWaiting);
        Assert.Contains(BacklogService.BranchFolderTakenText, settler.Reason);
    }

    [Fact]
    public async Task What_the_user_drops_first_needs_no_agent_any_more()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await End(s, item);
        var left = Assert.Single((await Look(s, ADay)).Leftovers).Facts;
        Assert.True(Settler(s)!.IsWaiting);
        Assert.Equal(BranchLedger.DropOutcome.Done, (await s.Branches!.DropAsync(Project, left.Name, left.Tip, "not needed", "the user", null, CancellationToken.None)).Outcome);
        await Look(s);
        Assert.Null(Settler(s));
    }

    [Fact]
    public async Task The_same_commit_gets_one_settling_item_and_another_only_when_the_user_asks()
    {
        using var s = await NewService();
        await End(s, await Worked(s));
        var left = Assert.Single((await Look(s, ADay)).Leftovers);
        await s.TickAsync(CancellationToken.None);
        await End(s, s.Store.Get(Settler(s)!.Id)!);
        await Look(s, ADay);
        Assert.Single(s.List(), i => i.Settles is not null);
        Assert.Equal(BacklogService.Outcome.Done, s.SettleBranch(Project, "app", left, byUser: true).Outcome);
        Assert.Equal(BacklogService.Outcome.Duplicate, s.SettleBranch(Project, "app", left, byUser: true).Outcome);
        Assert.Equal(2, s.List().Count(i => i.Settles is not null));
    }

    [Fact]
    public async Task Work_nobody_committed_counts_and_a_branch_gone_quiet_after_a_crash_is_found_by_the_next_daemon()
    {
        var db = Path.Combine(_temp.Path, "backlog.db");
        BacklogItem item;
        using (var s = await NewService(db))
        {
            var id = Queue(s);
            await s.TickAsync(CancellationToken.None);
            item = s.Store.Get(id)!;
            await File.WriteAllTextAsync(Path.Combine(item.Worktree!.Path, "a.txt"), "not committed\n");
        }
        // The agent and its daemon are gone, and nothing told the backlog.
        _live.Clear();
        using var after = await NewService(db);
        await Look(after);
        var left = Assert.Single((await Look(after, ADay)).Leftovers);
        Assert.Equal((item.Worktree!.Branch, 0, 1), (left.Facts.Name, left.Facts.Commits, left.Facts.Uncommitted));
        Assert.NotNull(Settler(after));
    }

    [Fact]
    public async Task An_item_with_work_left_cannot_be_forgotten_and_can_once_that_is_dropped()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await End(s, item);
        var why = await s.WorkLeftAsync(s.Store.Get(item.Id)!, CancellationToken.None);
        Assert.Contains($"bctl branches drop {item.Worktree!.Branch}", why);
        s.ClearEnded(Project, new HashSet<string> { item.Id });
        Assert.NotNull(s.Store.Get(item.Id));

        var tip = await Git(item.Worktree.Path, "rev-parse", "HEAD");
        Assert.Equal(BranchLedger.DropOutcome.Done,
            (await s.Branches!.DropAsync(Project, item.Worktree.Branch, tip, "not wanted", "the user", null, CancellationToken.None)).Outcome);
        Assert.Null(await s.WorkLeftAsync(s.Store.Get(item.Id)!, CancellationToken.None));
        Assert.Empty((await Look(s)).NotOnMain);
        Assert.False(Directory.Exists(item.Worktree.Path));
    }

    [Fact]
    public async Task A_worktree_made_by_hand_holds_new_work_and_no_agent_is_sent_to_it_unasked()
    {
        using var s = await NewService();
        var tree = Path.Combine(_temp.Path, "mine");
        await Git(Checkout, "worktree", "add", "-q", "-b", "mine", tree);
        await File.WriteAllTextAsync(Path.Combine(tree, "a.txt"), "work\n");
        await Look(s);
        var left = Assert.Single((await Look(s, ADay)).Leftovers);
        Assert.Equal("mine", left.Facts.Name);
        Assert.Null(Settler(s));
        Assert.Equal(BacklogWaits.Leftovers, s.WaitOf(s.Store.Get(Queue(s))!).Wait);
        Assert.Equal(BacklogService.Outcome.Done, s.SettleBranch(Project, "app", left, byUser: true).Outcome);
        Assert.Equal(tree, Settler(s)!.Cwd);
    }

    [Fact]
    public async Task Work_that_is_left_holds_new_work_and_is_settled_once_when_the_project_gets_another_key()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await End(s, item);
        await Look(s);
        var left = Assert.Single((await Look(s, ADay)).Leftovers);
        var settler = Settler(s)!;
        var next = Queue(s, "next");

        s.MoveProject(Project, "origin:app", "app");

        Assert.Equal(BacklogWaits.Leftovers, s.WaitOf(s.Store.Get(next)!).Wait);
        // A look that began before finds the same branch under the old key.
        Assert.Equal((BacklogService.Outcome.Duplicate, settler.Id), (s.SettleBranch(Project, "app", left, byUser: false) is var r ? r.Outcome : default, r.Item?.Id));
    }

    [Fact]
    public async Task A_branch_that_only_keeps_pictures_is_not_left_over_and_holds_no_new_work()
    {
        using var s = await NewService();
        var tree = Path.Combine(_temp.Path, "pictures");
        await Git(Checkout, "worktree", "add", "-q", "--detach", tree);
        await Git(tree, "checkout", "-q", "--orphan", "pictures");
        await File.WriteAllTextAsync(Path.Combine(tree, "shot.png"), "picture\n");
        await Git(tree, "add", "shot.png");
        await Git(tree, "commit", "-q", "-m", "pictures");
        await Git(tree, "push", "-q", "origin", "pictures");
        await Look(s);
        var now = await Look(s, ADay);
        Assert.Null(now.Problem);
        Assert.Empty(now.NotOnMain);
        Assert.Empty(now.Leftovers);
        var next = Queue(s, "next");
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, s.Store.Get(next)!.State);
        Assert.Equal(await Git(tree, "rev-parse", "HEAD"), await Git(Remote, "rev-parse", "pictures"));
    }

    [Fact]
    public async Task A_request_that_is_touched_leaves_the_branch_alone_and_one_that_is_not_or_is_closed_does_not()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await Git(item.Worktree!.Path, "push", "-q", "origin", item.Worktree.Branch);
        await End(s, item);
        _time.Advance(ADay);
        Request(item.Worktree.Branch);
        Assert.Equal(BranchStanding.Proposed, Assert.Single((await Look(s)).NotOnMain).Standing);
        Assert.Null(Settler(s));
        // Open, and nobody merges it.
        Assert.Single((await Look(s, ADay)).Leftovers);
        Assert.Contains("pull request #7 is open", Settler(s)!.Prompt);

        Request(item.Worktree.Branch);
        Assert.Empty((await Look(s)).Leftovers);
        // Closed without a merge.
        _requests = new GitHubWork(GitHubWorkStates.Ok);
        Assert.Single((await Look(s)).Leftovers);
    }

    private void Request(string branch) => _requests = new GitHubWork(GitHubWorkStates.Ok, PullRequestsTotal: 1)
    {
        PullRequests = [new GitHubPullRequest(7, "work", "https://example.com/7", null, false, 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), branch, "", false,
            "yes", null, [], new GitHubChecks("passed", 1, 0, 0, 0, 0, [], []), null, [])],
    };

    [Fact]
    public async Task An_agent_that_rests_with_work_left_is_asked_once_for_each_commit()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await Look(s);
        Assert.Empty(_asked);
        _finished = true;
        await s.TickAsync(CancellationToken.None);
        _time.Advance(BacklogSlot.AnswerGrace);
        await s.TickAsync(CancellationToken.None);
        Assert.True(s.SlotOf(s.Store.Get(item.Id)!)!.Finished);
        await Look(s);
        await Look(s);
        Assert.Contains(item.Worktree!.Branch, Assert.Single(_asked));
        await Git(item.Worktree.Path, "commit", "-q", "--allow-empty", "-m", "more");
        await Look(s);
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public async Task What_is_merged_goes_by_itself_and_its_item_has_landed()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await Git(item.Worktree!.Path, "push", "-q", "origin", item.Worktree.Branch);
        await End(s, item);
        await Look(s);
        Assert.Equal(BacklogLanding.Waiting, s.Store.Get(item.Id)!.Landing);
        // As a squash: another commit, with the same change.
        await Git(Checkout, "merge", "-q", "--squash", item.Worktree.Branch);
        await Git(Checkout, "commit", "-q", "-m", "work (#7)");
        await Git(Checkout, "push", "-q", "origin", "main");
        Assert.Empty((await Look(s)).NotOnMain);
        Assert.False(Directory.Exists(item.Worktree.Path));
        Assert.Equal("main", await Git(Remote, "for-each-ref", "--format=%(refname:short)", "refs/heads"));
        Assert.Equal((BacklogLanding.Landed, "removed"), (s.Store.Get(item.Id)!.Landing, s.Store.Get(item.Id)!.WorktreeState));
    }

    [Fact]
    public async Task A_repository_that_cannot_be_read_goes_on_holding_and_lets_nothing_be_forgotten()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await End(s, item);
        await Look(s, ADay);
        var next = Queue(s, "next");
        var (git, away) = (Path.Combine(Checkout, ".git", "HEAD"), Path.Combine(_temp.Path, "HEAD"));
        File.Move(git, away);
        var seen = _seen.Count;
        var now = await Look(s);
        Assert.True(now.Unread);
        Assert.NotNull(now.Problem);
        Assert.Equal(BacklogWaits.Leftovers, s.WaitOf(s.Store.Get(next)!).Wait);
        Assert.NotNull(await s.WorkLeftAsync(s.Store.Get(item.Id)!, CancellationToken.None));
        Assert.Equal(seen, _seen.Count);
        File.Move(away, git);
        Assert.Single((await Look(s)).Leftovers);
    }

    [Fact]
    public async Task The_first_item_of_a_project_waits_for_the_look_that_it_asks_for()
    {
        using var s = await NewService();
        var may = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mayLook = may.Task;
        s.NudgeOnChange = true;
        var id = Queue(s);
        await s.TickAsync(CancellationToken.None);
        var item = s.Store.Get(id)!;
        Assert.Equal((BacklogStates.Queued, BacklogWaits.Leftovers), (item.State, s.WaitOf(item).Wait));

        may.SetResult();
        // By itself: the end of the look lets it start.
        using var hang = TestTimeouts.HangToken();
        while (s.Store.Get(id)!.State != BacklogStates.Running) await Task.Delay(10, hang.Token);
    }

    [Fact]
    public async Task Over_the_wire_nothing_is_forgotten_and_a_drop_needs_a_reason_and_the_commit_that_was_seen()
    {
        using var s = await NewService();
        var item = await Worked(s);
        await End(s, item);
        var projects = new ProjectRegistry(null, _time, home: Path.Combine(_temp.Path, "home"));
        projects.Record(Checkout, new RepoIdentity(RepoIdentityStates.Repo, Checkout, Checkout, "main", false, null), opened: false);
        var project = Assert.Single(projects.List()).Key;
        var handler = new BacklogRpcHandler(s, projects);
        async Task<JsonElement> Call(string method, object args)
        {
            var sink = new MemoryStream();
            var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
            await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!, CancellationToken.None);
            return Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())
                .First(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number);
        }
        static string? Reason(JsonElement r) => r.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

        Assert.Equal("unmerged", Reason(await Call("backlog.remove", new { id = item.Id })));
        var cleared = (await Call("backlog.clear", new { })).GetProperty("result");
        Assert.Equal(0, cleared.GetProperty("removed").GetInt32());
        Assert.Contains(item.Worktree!.Branch, Assert.Single(cleared.GetProperty("kept").EnumerateArray()).GetString());
        Assert.NotNull(s.Store.Get(item.Id));

        var seen = Assert.Single((await Call("backlog.branches", new { project })).GetProperty("result").GetProperty("branches").EnumerateArray());
        // The window and bctl read times as milliseconds; bctl can't read the list at all when one is a text.
        Assert.InRange(seen.GetProperty("changedAt").GetInt64(), 1, _time.GetUtcNow().AddDays(1).ToUnixTimeMilliseconds());
        var (branch, tip) = (seen.GetProperty("name").GetString(), seen.GetProperty("tip").GetString());
        Assert.Equal("bad-request", Reason(await Call("backlog.dropBranch", new { project, branch, tip })));
        Assert.Equal("changed", Reason(await Call("backlog.dropBranch", new { project, branch, tip = new string('0', 40), reason = "old" })));
        Assert.Equal("unknown-branch", Reason(await Call("backlog.dropBranch", new { project, branch = "main", tip, reason = "old" })));
        // Who drops it is who asks, whatever the request says.
        var drop = (await Call("backlog.dropBranch", new { project, branch, tip, reason = "main has it", by = "the user" })).GetProperty("result").GetProperty("drop");
        Assert.Equal(("main has it", "a program", true), (drop.GetProperty("reason").GetString(), drop.GetProperty("by").GetString(), drop.GetProperty("bundle").GetBoolean()));
        var after = (await Call("backlog.branches", new { project })).GetProperty("result");
        var dropped = Assert.Single(after.GetProperty("dropped").EnumerateArray());
        Assert.Equal(_time.GetUtcNow().ToUnixTimeMilliseconds(), after.GetProperty("at").GetInt64());
        Assert.Equal(BranchDrops.Kept.TotalMilliseconds, dropped.GetProperty("until").GetInt64() - dropped.GetProperty("at").GetInt64());
        Assert.Null(Reason(await Call("backlog.remove", new { id = item.Id })));
    }

    [Fact]
    public async Task Two_left_behind_do_not_wait_for_each_other()
    {
        using var s = await NewService();
        await End(s, await Worked(s, "one"));
        await End(s, await Worked(s, "two"));
        Assert.Equal(2, (await Look(s, ADay)).Leftovers.Count());
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(2, s.List().Count(i => i.Settles is not null && i.State == BacklogStates.Running));
    }
}
