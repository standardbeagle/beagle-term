using System.Diagnostics;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="BranchStarts"/>: a branch's first own commit, how often it is read, and that no answer waits for it.</summary>
public sealed class BranchStartsTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private static BranchStarts.Branch Branch(string name) => new("/w", name, "main");

    [Theory]
    [InlineData("1766400000 1766400000\n1766500000 1766500000\n", 1766400000000)]
    [InlineData("1766400000 1766400000", 1766400000000)]
    // Rebased, so committed later than it was made; and one whose clock was ahead when it was made.
    [InlineData("1766400000 1766700000\n1766500000 1766700000\n", 1766400000000)]
    [InlineData("1766700000 1766400000", 1766400000000)]
    [InlineData("", null)]
    [InlineData("fatal: bad revision", null)]
    public void TheFirstLine_IsTheFirstCommit(string stdout, long? at) => Assert.Equal(at, BranchStarts.First(stdout));

    [Fact]
    public void AfterAMerge_TheFirstLaterCommitCounts()
    {
        const string log = "1766400000 1766400000\n1766500000 1766500000\n1766600000 1766600000\n";
        Assert.Equal(1766500000000, BranchStarts.First(log, 1766400000000));
        Assert.Null(BranchStarts.First(log, 1766600000000));
        // Made before the merge and rebased after it: on the branch since, and not older than the merge.
        Assert.Equal(1766450000000, BranchStarts.First("1766300000 1766500000\n", 1766450000000));
    }

    private static BranchStarts.Start Found(long? at) => new(at, Known: true);

    private static async Task<BranchStarts.Start> Settled(BranchStarts starts, BranchStarts.Branch branch)
    {
        starts.Of([branch]);
        await starts.Idle.WaitAsync(TestTimeouts.Hang);
        return starts.Of([branch])[branch];
    }

    [Fact]
    public async Task AnAsk_IsAnsweredWhileTheReadRuns_AndWhatTheReadFinds_IsKept()
    {
        var reads = 0;
        var git = new TaskCompletionSource<BranchStarts.Start>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var starts = new BranchStarts(_time) { Read = (_, _) => { Interlocked.Increment(ref reads); return git.Task; } };
        for (var ask = 0; ask < 3; ask++)
            Assert.Equal(new BranchStarts.Start(null, Known: false) { Coming = true, Unread = true }, starts.Of([Branch("a")])[Branch("a")]);
        git.SetResult(Found(7));
        await starts.Idle.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Found(7), starts.Of([Branch("a")])[Branch("a")]);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task AStartIsReadAgainAfterAWhile_AndAFailureTakesNothingBack()
    {
        var reads = 0;
        var fails = false;
        await using var starts = new BranchStarts(_time)
        {
            Read = (b, _) => { Interlocked.Increment(ref reads); return fails || b.Name == "bad" ? throw new IOException("no git") : Task.FromResult(Found(5)); },
        };
        Assert.Equal(Found(5), await Settled(starts, Branch("a")));
        // Read, and git could not say: that is not "no commit yet".
        Assert.Equal(new BranchStarts.Start(null, Known: false), await Settled(starts, Branch("bad")));
        Assert.Equal(2, reads);
        fails = true;
        _time.Advance(BranchStarts.Fresh);
        Assert.Equal(Found(5) with { Coming = true }, starts.Of([Branch("a")])[Branch("a")]);
        Assert.Equal(Found(5), await Settled(starts, Branch("a")));
        Assert.Equal(3, reads);
    }

    private sealed class SetClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task AClockSetBack_MakesNoStartFresh()
    {
        var clock = new SetClock();
        await using var starts = new BranchStarts(clock) { Read = (_, _) => Task.FromResult(Found(5)) };
        Assert.False((await Settled(starts, Branch("a"))).Coming);
        clock.Now -= TimeSpan.FromDays(1);
        Assert.True(starts.Of([Branch("a")])[Branch("a")].Coming);
    }

    [Fact]
    public async Task NoBranchKeepsAnotherOut_AndFourAreReadAtATime()
    {
        var gate = new Lock();
        var (now, most, begun) = (0, 0, new List<string>());
        using var go = new SemaphoreSlim(0);
        using var began = new SemaphoreSlim(0);
        await using var starts = new BranchStarts(_time)
        {
            Read = async (b, ct) =>
            {
                lock (gate)
                {
                    begun.Add(b.Name);
                    most = Math.Max(most, ++now);
                }
                began.Release();
                await go.WaitAsync(TestTimeouts.Hang, ct);
                lock (gate) now--;
                return Found(1);
            },
        };
        var asked = Enumerable.Range(0, 10).Select(i => Branch("b" + i) with { Root = "/w" + i }).ToList();
        starts.Of(asked);
        for (var i = 0; i < BranchStarts.MaxReads; i++) Assert.True(await began.WaitAsync(TestTimeouts.Hang));
        // Asked again and again while the first are slow: those behind them keep their place.
        starts.Of(asked);
        starts.Of(asked[..4]);
        go.Release(100);
        await starts.Idle.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(asked.Select(b => b.Name), begun.Order());
        Assert.Equal(["b0", "b1", "b2", "b3"], begun.Take(4).Order());
        Assert.Equal(BranchStarts.MaxReads, most);
        Assert.All(starts.Of(asked).Values, s => Assert.Equal(Found(1), s));
    }

    [Fact]
    public async Task AFolderThatHangs_IsGivenUp_AndHoldsNoSecondThread()
    {
        var reads = 0;
        using var began = new SemaphoreSlim(0);
        var never = new TaskCompletionSource<BranchStarts.Start>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var starts = new BranchStarts(_time)
        {
            Read = (b, _) =>
            {
                if (b.Root != "/hangs") return Task.FromResult(Found(3));
                Interlocked.Increment(ref reads);
                began.Release();
                return never.Task;
            },
        };
        var hangs = Branch("a") with { Root = "/hangs" };
        Assert.Equal(Found(3), await Settled(starts, Branch("b")));
        starts.Of([hangs]);
        Assert.True(await began.WaitAsync(TestTimeouts.Hang));
        _time.Advance(BranchStarts.ReadLimit);
        await starts.Idle.WaitAsync(TestTimeouts.Hang);
        Assert.Equal([default, Found(3)], starts.Of([hangs, Branch("b")]).Values);
        _time.Advance(BranchStarts.Fresh);
        Assert.Equal(default, await Settled(starts, hangs));
        Assert.Equal(1, reads);
        // It answers again, and so do later reads.
        never.SetResult(Found(9));
        using var hang = TestTimeouts.HangToken();
        while (await Settled(starts, hangs) != Found(9))
        {
            _time.Advance(BranchStarts.Fresh);
            await Task.Delay(5, hang.Token);
        }
    }

    [Fact]
    public async Task AFolderThatHangs_HoldsOneReader_HoweverManyBranchesAreAskedOfIt()
    {
        var never = new TaskCompletionSource<BranchStarts.Start>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var others = new SemaphoreSlim(0);
        await using var starts = new BranchStarts(_time)
        {
            Read = (b, _) =>
            {
                if (b.Root == "/hangs") return never.Task;
                others.Release();
                return Task.FromResult(Found(3));
            },
        };
        starts.Of([.. Enumerable.Range(0, 8).Select(i => Branch("h" + i) with { Root = "/hangs" }), Branch("a"), Branch("b")]);
        // Nobody has given the folder up yet: the clock stands still.
        for (var i = 0; i < 2; i++) Assert.True(await others.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task OnceTheDaemonStops_NothingInLineIsRead()
    {
        var reads = 0;
        using var began = new SemaphoreSlim(0);
        var starts = new BranchStarts(_time) { Read = async (_, ct) => { Interlocked.Increment(ref reads); began.Release(); await Task.Delay(Timeout.Infinite, ct); return default; } };
        starts.Of(Enumerable.Range(0, 10).Select(i => Branch("b" + i) with { Root = "/w" + i }));
        for (var i = 0; i < BranchStarts.MaxReads; i++) Assert.True(await began.WaitAsync(TestTimeouts.Hang));
        await starts.DisposeAsync().AsTask().WaitAsync(TestTimeouts.Hang);
        Assert.False(starts.Of([Branch("new")])[Branch("new")].Coming);
        Assert.Equal(BranchStarts.MaxReads, reads);
    }

    [Fact]
    public async Task Git_NamesTheFirstCommitThatIsNotOnTheDefaultBranch()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "branch-starts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await Git(root, null, "init", "-q", "-b", "main");
            await Git(root, "1766300000 +0000", "commit", "-q", "--allow-empty", "-m", "shared");
            await Git(root, null, "update-ref", "refs/remotes/origin/main", "HEAD");
            await Git(root, null, "branch", "empty");
            await Git(root, null, "checkout", "-q", "-b", "topic");
            await Git(root, "1766400000 +0000", "commit", "-q", "--allow-empty", "-m", "one");
            await Git(root, "1766500000 +0000", "commit", "-q", "--allow-empty", "-m", "two");
            var topic = new BranchStarts.Branch(root, "topic", "main");
            await using var starts = new BranchStarts(_time);
            Assert.Equal(Found(1766400000000), await Settled(starts, topic));
            Assert.Equal(Found(null), await Settled(starts, topic with { Name = "empty" }));
            // Git cannot say: there is no such default branch here.
            Assert.Equal(default, await Settled(starts, topic with { Default = "gone" }));
            Assert.Equal(Found(1766500000000), await Settled(starts, topic with { After = 1766400000000 }));
            Assert.Equal(Found(null), await Settled(starts, topic with { After = 1766500000000 }));
            // Rebased a day later, it is as old as it was.
            await Git(root, null, "checkout", "-q", "-b", "rebased");
            await Git(root, "1766586400 +0000", "commit", "-q", "--amend", "--allow-empty", "--no-edit", "--date", "1766500000 +0000");
            await Git(root, "1766586400 +0000", "rebase", "-q", "--force-rebase", "--keep-empty", "origin/main");
            Assert.Equal(Found(1766400000000), await Settled(starts, topic with { Name = "rebased" }));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task Git(string root, string? date, params string[] args)
    {
        var start = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git")) { WorkingDirectory = root, RedirectStandardError = true };
        foreach (var arg in (string[])["-c", "user.name=ann", "-c", "user.email=ann@example.invalid", "-c", "commit.gpgsign=false", .. args]) start.ArgumentList.Add(arg);
        if (date is not null) start.Environment["GIT_AUTHOR_DATE"] = start.Environment["GIT_COMMITTER_DATE"] = date;
        using var git = Process.Start(start)!;
        var error = await git.StandardError.ReadToEndAsync().WaitAsync(TestTimeouts.Hang);
        await git.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        Assert.True(git.ExitCode == 0, error);
    }

    [Fact]
    public async Task OnlyWhatTheAnswerNeeds_IsRead()
    {
        var asked = new List<BranchStarts.Branch>();
        var web = new ProjectEntry("key:web", "git", "web", "github.com/acme/web", "/w", null, [], default, default, false);
        (LiveTerminal, ProjectRef?, RepoIdentity) On(string id, string branch) => (new LiveTerminal(id, id, "claude", "working", default, null, "/w"),
            new ProjectRef(web.Key, "web", "git"), new RepoIdentity(RepoIdentityStates.Repo, "/w", "/w", branch));
        await using var starts = new BranchStarts(_time) { Read = (b, _) => { lock (asked) asked.Add(b); return Task.FromResult(Found(b.Name == "old" ? null : 0)); } };
        var host = new HostWork(new GitHubReposTests.Gh(), _time, new WorktrackTasksTests.Worktrack { Installed = false })
        {
            Everywhere = _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>([On("%1", "main"), On("%2", "open"), On("%3", "old"), On("%4", "topic")]),
            Starts = starts,
        };
        async Task<HostWork.Moment> Now(int merged, string branch = "gone")
        {
            var read = new GitHubWork(GitHubWorkStates.Ok, DefaultBranch: "main")
            {
                PullRequests = [new(1, "open", "u", "ann", false, 1, 2, "open", "abc", false, "yes", null, [], GitHubChecks.None, null, [])],
                Merged = [.. Enumerable.Range(1, merged).Select(i => new GitHubMergedPullRequest(i, "m", branch, 0, 0, i, false))],
            };
            var moment = await host.NowAsync(web, read, new TrackedTasks("ok"), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            await starts.Idle.WaitAsync(TestTimeouts.Hang);
            return moment;
        }
        // Too few to compare with: no start would change the answer.
        await Now(2);
        await host.NowAsync([web], CancellationToken.None, pieces: false).WaitAsync(TestTimeouts.Hang);
        Assert.Empty(asked);
        // But whether a merged name has newer work on it does, and only what came after its last merge.
        await Now(2, "old");
        Assert.Equal([new BranchStarts.Branch("/w", "old", "main", After: 2)], asked);

        var first = await Now(3, "old");
        Assert.True(first.IsReadingStarts(web));
        Assert.Equal("start-not-read", first.Pieces(first.Projects[0]).Single(p => p.Branch == "topic").Late!.Missing);
        Assert.Equal([new BranchStarts.Branch("/w", "old", "main", After: 3), new BranchStarts.Branch("/w", "topic", "main")], asked.Skip(1).OrderBy(b => b.Name));

        var then = await Now(3, "old");
        Assert.False(then.IsReadingStarts(web));
        Assert.Equal("late", then.Pieces(then.Projects[0]).Single(p => p.Branch == "topic").Late!.State);
        Assert.Null(then.Pieces(then.Projects[0]).Single(p => p.Branch == "old").Late);
        Assert.Equal(3, asked.Count);
    }
}
