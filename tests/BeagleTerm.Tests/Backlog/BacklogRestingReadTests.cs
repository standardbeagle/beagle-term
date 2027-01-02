using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// What the backlog's watch reads of the folders of agents that rest, over the host's git. The order of steps is the model's
/// (tests/Statewalk/models/backlog-folder-read.kdl); here is what it costs, and the looks that are joined.
/// </summary>
public sealed class BacklogRestingReadTests : IDisposable
{
    private static readonly BacklogAgentFacts AtWork = new("working", OwnWord: true);
    private readonly TestTempDir _temp = TestTempDir.Create("resting-read");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.Zero));
    private readonly Dictionary<string, string> _folders = [];
    private readonly Dictionary<string, BacklogAgentFacts> _facts = [];
    private readonly BacklogMain _main;
    private readonly BacklogService _service;
    private IReadOnlyList<(string, string, DateTime)> _terminals = [];
    private string Checkout => Path.Combine(_temp.Path, "app");

    public BacklogRestingReadTests()
    {
        _main = new BacklogMain(_time);
        _service = new BacklogService(new BacklogStore(null), _time, maxRunning: 100, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "d1", ProjectRoot = _ => Checkout, IsLive = _ => true, AgentFolders = () => [Checkout],
            Worktrees = new GitBacklogWorktrees(), Main = _main, Terminals = () => _terminals,
            Branches = new BranchLedger(_main, new BranchDrops(Path.Combine(_temp.Path, "drops"), _time), _time) { FoldersOf = _ => [Checkout], RequestsOf = (_, _) => Task.FromResult<GitHubWork?>(null) },
            FactsOf = pid => _facts.GetValueOrDefault(pid, AtWork),
            Start = (item, _, cwd, _) =>
            {
                _folders[item.Id] = cwd;
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
    }

    public void Dispose()
    {
        _service.Dispose();
        _temp.Dispose();
    }

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TestTimeouts.Hang, NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private BacklogItem Get(string id) => _service.Store.Get(id)!;
    private static string FileOf(int i) => $"src/n{i}/a.cs";
    private Task Change(string id, string file) => File.WriteAllTextAsync(Path.Combine(_folders[id], file), "changed\n");
    private Task Look() => _service.WatchAsync(CancellationToken.None, BacklogService.WorkLookEvery);

    /// <summary>That many items at work, each in a worktree of its own, with a file of its own in its plan.</summary>
    private async Task<List<string>> Started(int count)
    {
        Directory.CreateDirectory(Checkout);
        await Git(Checkout, "init", "-q", "-b", "main");
        for (var i = 0; i < count; i++)
        {
            Directory.CreateDirectory(Path.Combine(Checkout, $"src/n{i}"));
            await File.WriteAllTextAsync(Path.Combine(Checkout, FileOf(i)), $"first {i}\n");
        }
        await Git(Checkout, "add", ".");
        await Git(Checkout, "commit", "-q", "-m", "first");
        var head = await Git(Checkout, "rev-parse", "HEAD");
        List<string> ids = [];
        for (var i = 0; i < count; i++)
        {
            ids.Add(_service.Add(new BacklogService.AddRequest("app", "app", BacklogAgents.Claude, $"do {i}", $"Item {i}", null, BacklogPriority.Normal, null, null, null)).Item!.Id);
            var plan = new WorkPlan { Revision = 0, Summary = "x", Touches = [$"src/n{i}"], CheckedCommit = head, CheckedAt = DateTime.UnixEpoch, WrittenBy = WorkPlan.Client, WrittenAt = DateTime.UnixEpoch };
            Assert.Equal(BacklogService.Outcome.Done, _service.SetPlan(ids[i], plan, 0).Outcome);
        }
        for (var i = 0; i < count + 4 && _folders.Count < count; i++) await _service.TickAsync(CancellationToken.None);
        Assert.All(ids, id => Assert.Equal(BacklogStates.Running, Get(id).State));
        Assert.Equal(count, _folders.Values.Distinct().Count());
        return ids;
    }

    /// <summary>They have committed something that is not on main, their turns end, and the time is over in which one may still go on by itself.</summary>
    private async Task Rest(params IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            await File.WriteAllTextAsync(Path.Combine(_folders[id], "done.cs"), id);
            await Git(_folders[id], "add", "done.cs");
            await Git(_folders[id], "commit", "-q", "-m", "work");
        }
        foreach (var id in ids) _facts["p-" + id] = new("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false, IdleSince: _time.GetUtcNow().UtcDateTime);
        await _service.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace);
        await _service.TickAsync(CancellationToken.None);
    }

    /// <summary>The folders git was asked for the files of meanwhile, and how many gits were started in all.</summary>
    private async Task<(List<string> Read, int Gits)> During(Func<Task> what)
    {
        List<string> read = [];
        var gits = 0;
        void Note(string folder, IReadOnlyList<string> args)
        {
            if (!folder.StartsWith(_temp.Path, StringComparison.Ordinal)) return;
            lock (read)
            {
                gits++;
                if (args.Contains("status")) read.Add(folder);
            }
        }
        RepositoryGit.Asked += Note;
        try { await what(); }
        finally { RepositoryGit.Asked -= Note; }
        return (read, gits);
    }

    [Fact]
    public async Task Of_eighty_agents_at_rest_and_three_at_work_a_second_look_reads_only_the_three()
    {
        var ids = await Started(83);
        string[] atWork = [.. ids.Take(3).Select(id => _folders[id]).Order(StringComparer.Ordinal)];
        await Rest(ids.Skip(3));
        Assert.Equal(83, (await During(Look)).Read.Distinct().Count());

        _time.Advance(BacklogService.WorkLookEvery);
        var second = await During(Look);
        Assert.Equal(atWork, second.Read.Order(StringComparer.Ordinal));
        _time.Advance(TimeSpan.FromSeconds(9));
        var third = await During(Look);
        Assert.Empty(third.Read);
        // Nor anything else that grows with the number of those that rest.
        Assert.True(second.Gits < 40 && third.Gits < 10, $"{second.Gits} and {third.Gits} gits were started");
    }

    [Fact]
    public async Task A_file_changed_by_hand_beside_a_resting_agent_is_seen_within_ten_minutes()
    {
        var id = (await Started(1))[0];
        await Rest(id);
        await Look();
        await Change(id, FileOf(0));

        _time.Advance(FolderReading.GoodFor - TimeSpan.FromSeconds(1));
        await Look();
        Assert.Equal(["done.cs"], Get(id).ChangedPaths);
        _time.Advance(TimeSpan.FromSeconds(1));
        await Look();
        Assert.Equal(["done.cs", FileOf(0)], Get(id).ChangedPaths);
    }

    [Fact]
    public async Task Letting_go_of_files_reads_the_folder_then()
    {
        var id = (await Started(1))[0];
        await Rest(id);
        await Look();
        await Change(id, FileOf(0));

        var (outcome, _, problem) = await _service.ReleaseFilesAsync(id, [FileOf(0)], null, byUser: true, CancellationToken.None);

        Assert.Equal(BacklogService.Outcome.Refused, outcome);
        Assert.Contains(FileOf(0), problem);
    }

    [Fact]
    public async Task Work_that_came_to_main_has_not_landed_while_a_file_changed_by_hand_is_open()
    {
        var id = (await Started(1))[0];
        await Rest(id);
        await Look();
        await File.WriteAllTextAsync(Path.Combine(_folders[id], "by-hand.cs"), "x");
        await Git(Checkout, "merge", "-q", "--no-edit", await Git(_folders[id], "rev-parse", "HEAD"));

        await Look();
        Assert.Null(Get(id).Landing);

        File.Delete(Path.Combine(_folders[id], "by-hand.cs"));
        _time.Advance(FolderReading.GoodFor);
        await Look();
        Assert.Equal(BacklogLanding.Landed, Get(id).Landing);
    }

    [Fact]
    public async Task A_word_on_how_an_item_ended_reads_its_folder_at_once_and_nobody_elses()
    {
        var ids = await Started(2);
        await Rest(ids);
        await Look();
        await Change(ids[0], FileOf(0));

        var (read, _) = await During(async () =>
        {
            _service.NudgeOnChange = true;
            Assert.Equal(BacklogService.Outcome.Done, _service.SetLanding(ids[0], BacklogLanding.Landed));
            for (var until = DateTime.UtcNow + TestTimeouts.Hang; Get(ids[0]).ChangedPaths?.Contains(FileOf(0)) != true && DateTime.UtcNow < until;) await Task.Delay(20);
            Assert.Equal(["done.cs", FileOf(0)], Get(ids[0]).ChangedPaths);
            _service.NudgeOnChange = false;
        });

        Assert.Contains(_folders[ids[0]], read);
        Assert.DoesNotContain(_folders[ids[1]], read);
    }

    [Fact]
    public async Task Another_terminal_that_did_something_in_the_folder_has_it_read_again()
    {
        var ids = await Started(2);
        await Rest(ids);
        await Look();
        _time.Advance(BacklogService.WorkLookEvery);
        _terminals = [("p-shell", Path.Combine(_folders[ids[0]], "src"), _time.GetUtcNow().UtcDateTime), ("p-" + ids[1], _folders[ids[1]], _time.GetUtcNow().UtcDateTime)];

        // The agent's own terminal says nothing: whether it rests is known better.
        Assert.Equal([_folders[ids[0]]], (await During(Look)).Read);
        _time.Advance(BacklogService.WorkLookEvery);
        _terminals = [];
        Assert.Empty((await During(Look)).Read);
    }

    [Fact]
    public async Task A_main_that_moved_reads_no_folder_and_is_compared_with_what_was_read()
    {
        var ids = await Started(3);
        await Change(ids[0], FileOf(0));
        await Rest(ids);
        await Look();
        Assert.Equal(["done.cs", FileOf(0)], Get(ids[0]).ChangedPaths);

        // Somebody else's work comes to main.
        await File.WriteAllTextAsync(Path.Combine(Checkout, "other.cs"), "x");
        await Git(Checkout, "add", "other.cs");
        await Git(Checkout, "commit", "-q", "-m", "other");
        _time.Advance(BacklogService.WorkLookEvery);
        Assert.Empty((await During(Look)).Read);
        Assert.Equal(["done.cs", FileOf(0)], Get(ids[0]).ChangedPaths);

        // Its own does, and was changed by hand since: that it is free again is not said by what was read before.
        await File.WriteAllTextAsync(Path.Combine(_folders[ids[0]], "done.cs"), "newer");
        await Git(Checkout, "merge", "-q", "--no-edit", await Git(_folders[ids[0]], "rev-parse", "HEAD"));
        _time.Advance(BacklogService.WorkLookEvery);

        Assert.Equal([_folders[ids[0]]], (await During(Look)).Read);
        Assert.Equal(["done.cs", FileOf(0)], Get(ids[0]).ChangedPaths);
    }

    [Fact]
    public async Task A_commit_that_another_reader_of_the_folder_saw_first_is_still_told_to_the_item()
    {
        var id = (await Started(1))[0];
        await Rest(id);
        await Look();
        await Change(id, FileOf(0));
        await Git(_folders[id], "commit", "-q", "-a", "-m", "more");

        await _main.Files.ReadAsync(_folders[id], CancellationToken.None);
        await Look();

        Assert.Equal(["done.cs", FileOf(0)], Get(id).ChangedPaths);
    }

    [Fact]
    public async Task Looks_asked_for_during_one_and_soon_after_are_one()
    {
        var id = (await Started(1))[0];
        await Rest(id);
        var (asked, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var looks = 0;
        var s = _service;
        await using var _ = new Undo(() => RepositoryGit.Asked -= Note);
        RepositoryGit.Asked += Note;
        void Note(string folder, IReadOnlyList<string> args)
        {
            if (folder != _folders[id] || !args.Contains("status")) return;
            Interlocked.Increment(ref looks);
            asked.TrySetResult();
            go.Task.Wait(TestTimeouts.Hang);
        }

        var first = Task.Run(() => s.WatchSoonAsync("one", CancellationToken.None));
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        var second = s.WatchSoonAsync("two", CancellationToken.None);
        // It is waited for by the second; these leave it to that one.
        for (var i = 0; i < 5; i++) await s.WatchSoonAsync("more", CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        await Change(id, FileOf(0));
        go.SetResult();
        await first.WaitAsync(TestTimeouts.Hang);
        Assert.False(second.IsCompleted);

        // Changed so that the follow-up has a reason to read, which shows that it came.
        _facts["p-" + id] = AtWork;
        await s.TickAsync(CancellationToken.None);
        for (var left = TestTimeouts.Hang; !second.IsCompleted && left > TimeSpan.Zero; left -= TimeSpan.FromMilliseconds(20))
        {
            _time.Advance(BacklogService.WorkLookEvery);
            await Task.Delay(20);
        }
        await second.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(2, looks);
    }

    private sealed class Undo(Action what) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            what();
            return ValueTask.CompletedTask;
        }
    }
}
