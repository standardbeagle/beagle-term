using System.Diagnostics;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="BranchStarts"/>: a branch's first own commit, how often it is read, and that an answer does not wait long for it.</summary>
public sealed class BranchStartsTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private static BranchStarts.Branch Branch(string name) => new("/w", name, "main");

    [Theory]
    [InlineData("1766400000\n1766500000\n", 1766400000000)]
    [InlineData("1766400000", 1766400000000)]
    [InlineData("", null)]
    [InlineData("fatal: bad revision", null)]
    public void TheFirstLine_IsTheFirstCommit(string stdout, long? at) => Assert.Equal(at, BranchStarts.First(stdout));

    [Fact]
    public async Task AStartIsKeptForAWhile_AndAFailureIsNoStart()
    {
        var reads = 0;
        var starts = new BranchStarts(_time)
        {
            Read = (b, _) => { Interlocked.Increment(ref reads); return b.Name == "bad" ? throw new IOException("no git") : Task.FromResult<long?>(5); },
        };
        BranchStarts.Branch[] asked = [Branch("a"), Branch("a"), Branch("bad")];
        for (var i = 0; i < 2; i++)
            Assert.Equal([(Branch("a"), 5L)], (await starts.OfAsync(asked, CancellationToken.None).WaitAsync(TestTimeouts.Hang)).Select(s => (s.Key, s.Value)));
        Assert.Equal(2, reads);
        _time.Advance(BranchStarts.Fresh);
        await starts.OfAsync(asked, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(4, reads);
    }

    [Fact]
    public async Task ASlowOne_IsLeftOut_AndReadAgainNextTime()
    {
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = true;
        var starts = new BranchStarts(_time)
        {
            Read = async (_, ct) =>
            {
                if (!slow) return 7;
                began.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            },
        };
        var first = starts.OfAsync([Branch("a")], CancellationToken.None);
        await began.Task.WaitAsync(TestTimeouts.Hang);
        _time.Advance(BranchStarts.Budget);
        Assert.Empty(await first.WaitAsync(TestTimeouts.Hang));
        slow = false;
        Assert.Equal(7, (await starts.OfAsync([Branch("a")], CancellationToken.None).WaitAsync(TestTimeouts.Hang))[Branch("a")]);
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
            var known = await new BranchStarts().OfAsync([new(root, "topic", "main"), new(root, "empty", "main"), new(root, "topic", "gone")], CancellationToken.None)
                .WaitAsync(TestTimeouts.Hang);
            Assert.Equal([(new BranchStarts.Branch(root, "topic", "main"), 1766400000000L)], known.Select(k => (k.Key, k.Value)));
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
    public async Task OnlyBranchesWithoutAPullRequest_AreRead_AndOnlyForAnAnswerWithPieces()
    {
        var asked = new List<BranchStarts.Branch>();
        var web = new ProjectEntry("key:web", "git", "web", "github.com/acme/web", "/w", null, [], default, default, false);
        (LiveTerminal, ProjectRef?, RepoIdentity) On(string id, string branch) => (new LiveTerminal(id, id, "claude", "working", default, null, "/w"),
            new ProjectRef(web.Key, "web", "git"), new RepoIdentity(RepoIdentityStates.Repo, "/w", "/w", branch));
        var host = new HostWork(new GitHubReposTests.Gh(), _time, new WorktrackTasksTests.Worktrack { Installed = false })
        {
            Everywhere = _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>([On("%1", "main"), On("%2", "open"), On("%3", "old"), On("%4", "topic")]),
            Starts = new BranchStarts(_time) { Read = (b, _) => { lock (asked) asked.Add(b); return Task.FromResult<long?>(0); } },
        };
        GitHubWork Read(int merged) => new(GitHubWorkStates.Ok, DefaultBranch: "main")
        {
            PullRequests = [new(1, "open", "u", "ann", false, 1, 2, "open", "abc", false, "yes", null, [], GitHubChecks.None, null, [])],
            Merged = [.. Enumerable.Range(1, merged).Select(i => new GitHubMergedPullRequest(i, "m", "old", 0, 0, i, false))],
        };
        // Too few to compare with: no start would change the answer.
        await host.NowAsync(web, Read(2), new TrackedTasks("ok"), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        await host.NowAsync([web], CancellationToken.None, pieces: false).WaitAsync(TestTimeouts.Hang);
        Assert.Empty(asked);

        var moment = await host.NowAsync(web, Read(3), new TrackedTasks("ok"), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal([new BranchStarts.Branch("/w", "topic", "main")], asked);
        Assert.Equal("late", moment.Pieces(moment.Projects[0]).Single(p => p.Branch == "topic").Late!.State);
    }
}
