using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.ProjectView;

/// <summary>What the project overview costs when it is asked for again: repositories read from disk, and git started.</summary>
public sealed class RepeatedOverviewCostTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("overview-cost");
    private string App => Path.Combine(_temp.Path, "app");

    public void Dispose() => _temp.Dispose();

    /// <summary>As if everything in the repository had been written a while ago: what was written just now is always read again.</summary>
    private static void Settle(string repository)
    {
        foreach (var file in Directory.EnumerateFiles(repository, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
    }

    private static LiveTerminal At(string id, string folder) => new(id, "claude", "claude", ActivityClassifier.Working, DateTime.UtcNow, null, folder);

    [Fact]
    public async Task ARepositoryIsReadOnce_WhileNothingInItChanges_AndAtOnceWhenSomethingDoes()
    {
        PreparedRepo.Copy(App, "feature", [], PreparedCommit.Base("x"));
        var (src, docs, plain) = (Path.Combine(App, "src"), Path.Combine(App, "docs"), Path.Combine(_temp.Path, "plain"));
        foreach (var folder in (string[])[src, docs, plain]) Directory.CreateDirectory(folder);
        Settle(App);
        await using var daemon = Daemon.CreateIsolatedForTests();
        var overview = daemon.ProjectSummaryForTests;
        overview.Snapshot = () => null;
        // Five terminals in four folders.
        overview.Live = () => [At("a", App), At("b", src), At("c", src), At("d", docs), At("e", plain)];
        var repos = daemon.ProcessHandlerForTests.Repos;
        var reads = 0;
        var observed = repos.Observed;
        repos.Observed = (folder, identity) =>
        {
            if (folder.StartsWith(_temp.Path, StringComparison.Ordinal)) Interlocked.Increment(ref reads);
            observed?.Invoke(folder, identity);
        };
        async Task<string[]> Branches() =>
            [.. (await overview.EveryTerminalAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang)).Select(t => t.Repo.Branch ?? "none")];

        Assert.Equal(["feature", "feature", "feature", "feature", "none"], await Branches());
        Assert.Equal(4, reads);
        for (var again = 0; again < 10; again++) Assert.Equal(["feature", "feature", "feature", "feature", "none"], await Branches());
        Assert.Equal(4, reads);

        await File.WriteAllTextAsync(Path.Combine(App, ".git", "HEAD"), "ref: refs/heads/main\n");
        Assert.Equal(["main", "main", "main", "main", "none"], await Branches());

        // A repository made inside another one, and one made where there was none.
        foreach (var folder in (string[])[docs, plain])
        {
            PreparedRepo.Copy(Path.Combine(_temp.Path, "made-" + Path.GetFileName(folder)), "feature", [], PreparedCommit.Base("x"));
            Directory.Move(Path.Combine(_temp.Path, "made-" + Path.GetFileName(folder), ".git"), Path.Combine(folder, ".git"));
        }
        Assert.Equal(["main", "main", "main", "feature", "feature"], await Branches());
    }

    [Fact]
    public async Task WhoAsksWhileAnAnswerIsMade_GetsThatOne()
    {
        using var go = new ManualResetEventSlim();
        using var began = new SemaphoreSlim(0);
        var snapshots = 0;
        var overview = new ProjectSummaryRpcHandler(new FakeTimeProvider())
        {
            Snapshot = () =>
            {
                Interlocked.Increment(ref snapshots);
                began.Release();
                go.Wait(TestTimeouts.Hang);
                return null;
            },
            Live = () => [At("a", App)],
        };
        var asked = Enumerable.Range(0, 5).Select(_ => overview.EveryTerminalAsync(CancellationToken.None)).ToList();
        using var gone = new CancellationTokenSource();
        var leaves = overview.EveryTerminalAsync(gone.Token);
        Assert.True(await began.WaitAsync(TestTimeouts.Hang));
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaves).WaitAsync(TestTimeouts.Hang);
        go.Set();
        // The one who left took it from nobody.
        foreach (var answer in asked) Assert.Single(await answer.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(1, snapshots);

        await overview.EveryTerminalAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(2, snapshots);
    }

    [Fact]
    public async Task ABranchsStart_IsAskedOfGitAgain_OnlyWhenOneOfTheTwoBranchesMoved()
    {
        PreparedRepo.Copy(App, "feature", [], PreparedCommit.Base("x"), PreparedCommit.On("feature", "a"));
        await Git("update-ref", "refs/remotes/origin/main", "main");
        Settle(App);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var starts = new BranchStarts(time);
        var branch = new BranchStarts.Branch(App, "feature", "main");
        var logs = new List<string>();
        void Note(string folder, IReadOnlyList<string> args)
        {
            if (folder == App) lock (logs) logs.Add(args[0]);
        }
        async Task<List<string>> Asked()
        {
            lock (logs) logs.Clear();
            time.Advance(BranchStarts.Fresh);
            starts.Of([branch]);
            await starts.Idle.WaitAsync(TestTimeouts.Hang);
            Assert.NotNull(starts.Of([branch])[branch].At);
            lock (logs) return [.. logs];
        }
        RepositoryGit.Asked += Note;
        try
        {
            Assert.Equal(["for-each-ref", "log"], await Asked());
            for (var again = 0; again < 5; again++) Assert.Empty(await Asked());

            // Another branch moves: what this one holds is no other for it.
            await Git("branch", "other");
            Assert.Equal(["for-each-ref"], await Asked());
            await Git("commit", "-q", "--allow-empty", "-m", "more");
            Assert.Equal(["for-each-ref", "log"], await Asked());
        }
        finally { RepositoryGit.Asked -= Note; }
    }

    [Fact]
    public async Task ABranchsStart_IsKnown_ThoughAnotherReferenceIsBroken()
    {
        PreparedRepo.Copy(App, "feature", [], PreparedCommit.Base("x"), PreparedCommit.On("feature", "a"));
        await Git("update-ref", "refs/remotes/origin/main", "main");
        // As a power cut leaves it: git then lists no references at all.
        await File.WriteAllTextAsync(Path.Combine(App, ".git", "refs", "heads", "broken"), new string('1', 40) + "\n");
        await using var starts = new BranchStarts(new FakeTimeProvider(DateTimeOffset.UtcNow));
        var branch = new BranchStarts.Branch(App, "feature", "main");
        starts.Of([branch]);
        await starts.Idle.WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(starts.Of([branch])[branch].At);
    }

    private async Task Git(params string[] args)
    {
        // Not through RepositoryGit, which is what is counted.
        var r = await BeagleTerm.Utilities.ProcessRunner.RunCappedAsync("git", ["-C", App, .. args], CancellationToken.None,
            new BeagleTerm.Utilities.ProcessRunner.Options { Timeout = TestTimeouts.Hang, NullStandardInput = true });
        Assert.True(r.ExitCode == 0, r.Stderr);
    }
}
