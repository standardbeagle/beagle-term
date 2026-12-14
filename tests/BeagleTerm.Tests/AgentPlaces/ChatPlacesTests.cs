using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.AgentPlaces;

/// <summary>
/// A chat's place (docs/design/agent-chat-improvements.md §6.3): the daemon reads where an agent works and the git
/// state there — once per working tree at a time, within a budget, never by fetching, and unknown rather than clean
/// when it cannot say. Real repositories in temp directories; never the developer's files.
/// </summary>
public sealed class ChatPlacesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagle-chat-place-" + Guid.NewGuid().ToString("N"));

    public ChatPlacesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        // Loose objects under .git/objects are read-only; Windows refuses those on delete.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ── The one parse of `git status --porcelain=v2 --branch` ──────────────────────────────────

    [Fact]
    public void ParseStatusCounts_CountsChangedUntrackedAndUnmerged_AndReadsAheadBehind()
    {
        const string output = """
            # branch.oid 0123456789abcdef0123456789abcdef01234567
            # branch.head main
            # branch.upstream origin/main
            # branch.ab +2 -1
            1 .M N... 100644 100644 100644 aaaa bbbb src/a.cs
            1 M. N... 100644 100644 100644 aaaa bbbb src/b.cs
            2 R. N... 100644 100644 100644 aaaa bbbb R100 src/c.cs	src/old.cs
            u UU N... 100644 100644 100644 100644 aaaa bbbb cccc src/d.cs
            ? notes.txt
            ? scratch/
            ! ignored.log
            """;

        var (dirty, untracked, ahead, behind) = GitWorktreeOps.ParseStatusCounts(output);

        Assert.Equal(4, dirty);
        Assert.Equal(2, untracked);
        Assert.Equal(2, ahead);
        Assert.Equal(1, behind);
    }

    [Fact]
    public void ParseStatusCounts_WithNoUpstream_LeavesAheadAndBehindUnknown()
    {
        var (dirty, untracked, ahead, behind) = GitWorktreeOps.ParseStatusCounts(
            "# branch.oid 0123\r\n# branch.head main\r\n? new.txt\r\n");

        Assert.Equal(0, dirty);
        Assert.Equal(1, untracked);
        Assert.Null(ahead);
        Assert.Null(behind);
    }

    [Theory]
    [InlineData("off", true)]
    [InlineData(" OFF ", true)]
    [InlineData("Off", true)]
    [InlineData("on", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TheHostSwitch_IsOffOnlyForOff(string? value, bool off) =>
        Assert.Equal(off, ChatPlaces.IsSwitchedOff(value));

    // ── Real repositories ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ARepository_ReportsItsRootBranchProjectAndGitState()
    {
        var repo = NewRepo("shop");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "changed");
        File.WriteAllText(Path.Combine(repo, "new.txt"), "untracked");
        var sub = Directory.CreateDirectory(Path.Combine(repo, "src")).FullName;

        var place = await RealPlaces().RefreshAsync(sub);

        Assert.NotNull(place);
        Assert.Equal(sub, place!.Cwd);
        Assert.Equal(Canonical(repo), Canonical(place.Root!));
        Assert.Equal("main", place.Branch);
        Assert.Equal("shop", place.Project);
        Assert.Null(place.Folder);
        Assert.False(place.IsLinkedWorktree);
        Assert.False(place.Detached);
        Assert.NotNull(place.Git);
        Assert.Equal(1, place.Git!.Dirty);
        Assert.Equal(1, place.Git.Untracked);
        // No upstream: not known, never zero.
        Assert.Null(place.Git.Ahead);
        Assert.Null(place.Git.Behind);
    }

    [Fact]
    public async Task AClone_CountsCommitsAheadOfItsUpstream_WithoutFetching()
    {
        var origin = NewRepo("origin");
        var clone = Path.Combine(_root, "clone");
        Git(_root, "clone", "-q", origin, clone);
        File.WriteAllText(Path.Combine(clone, "b.txt"), "b");
        Git(clone, "add", "b.txt");
        Commit(clone, "ahead");

        var place = await RealPlaces().RefreshAsync(clone);

        Assert.Equal(new ChatGitSummary(0, 0, 1, 0), place!.Git);
    }

    [Fact]
    public async Task ALinkedWorktree_IsMarked_AndNamesItsMainRepositorysProject()
    {
        var repo = NewRepo("api");
        var wt = Path.Combine(_root, "api-feature");
        Git(repo, "worktree", "add", "-q", "-b", "feature", wt);

        var place = await RealPlaces().RefreshAsync(wt);

        Assert.True(place!.IsLinkedWorktree);
        Assert.Equal("feature", place.Branch);
        Assert.Equal("api", place.Project);
        Assert.Equal(Canonical(wt), Canonical(place.Root!));
        Assert.Equal(new ChatGitSummary(0, 0, null, null), place.Git);
    }

    [Fact]
    public async Task ADetachedHead_IsMarked_AndHasNoBranch()
    {
        var repo = NewRepo("tool");
        Git(repo, "checkout", "-q", "--detach");

        var place = await RealPlaces().RefreshAsync(repo);

        Assert.True(place!.Detached);
        Assert.Null(place.Branch);
    }

    [Fact]
    public async Task AFolderInNoRepository_IsNamedByItsFolder_AndHasNoGitState()
    {
        var plain = Directory.CreateDirectory(Path.Combine(_root, "notes", "today")).FullName;
        var ran = 0;
        var places = new ChatPlaces(RepoOfDisk, runGit: (_, _, _) => { ran++; return Task.FromResult(Ok("")); }, gitEnabled: true);

        var place = await places.RefreshAsync(plain);

        Assert.Null(place!.Root);
        Assert.Null(place.Project);
        Assert.Equal("notes/today", place.Folder);
        Assert.Null(place.Git);
        Assert.Equal(0, ran);
    }

    // ── Budget, switch, cache ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AStatusThatOutlivesItsBudget_IsUnknown_NotClean()
    {
        var never = new TaskCompletionSource<GitCommandResult>();
        CancellationToken seen = default;
        var places = new ChatPlaces(FakeRepo, runGit: (_, _, ct) => { seen = ct; return never.Task; },
            budget: TimeSpan.FromMilliseconds(50), gitEnabled: true);

        var place = await places.RefreshAsync("/work/shop").WaitAsync(TestTimeouts.Hang);

        Assert.NotNull(place);
        Assert.Equal("/work/shop", place!.Root);
        Assert.Null(place.Git);
        // The git process is told to stop as well, not merely left behind.
        Assert.True(seen.IsCancellationRequested);
    }

    [Fact]
    public async Task AFailedStatus_IsUnknown()
    {
        var places = new ChatPlaces(FakeRepo,
            runGit: (_, _, _) => Task.FromResult(new GitCommandResult { ExitCode = 128, Stdout = "", Stderr = "fatal" }),
            gitEnabled: true);

        Assert.Null((await places.RefreshAsync("/work/shop"))!.Git);
    }

    [Fact]
    public async Task SwitchedOff_NeverRunsGit_ButStillReportsThePlace()
    {
        var ran = 0;
        var places = new ChatPlaces(FakeRepo, runGit: (_, _, _) => { ran++; return Task.FromResult(Ok("")); }, gitEnabled: false);

        var place = await places.RefreshAsync("/work/shop");

        Assert.Equal(0, ran);
        Assert.Equal("main", place!.Branch);
        Assert.Null(place.Git);
    }

    [Fact]
    public async Task OneTree_RunsGitOnceAtATime_ReusesTheReadBriefly_ThenReadsAgain()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T00:00:00Z"));
        var calls = 0;
        var gate = new TaskCompletionSource<GitCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        string[]? args = null;
        var places = new ChatPlaces(FakeRepo, runGit: (a, dir, _) =>
        {
            Interlocked.Increment(ref calls);
            args = a.ToArray();
            Assert.Equal("/work/shop", dir);
            return gate.Task;
        }, time: time, budget: Timeout.InfiniteTimeSpan, gitEnabled: true);

        // Two chats in one tree ending their turns together: one git run.
        var first = places.RefreshAsync("/work/shop");
        var second = places.RefreshAsync("/work/shop/src");
        gate.SetResult(Ok("# branch.ab +3 -0\n1 .M N... 1 1 1 a b f\n"));
        var a1 = await first.WaitAsync(TestTimeouts.Hang);
        var a2 = await second.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(1, calls);
        Assert.Equal(new ChatGitSummary(1, 0, 3, 0), a1!.Git);
        Assert.Equal(a1.Git, a2!.Git);
        // Never a fetch, never an index lock.
        Assert.NotNull(args);
        Assert.Equal(["--no-optional-locks", "status", "--porcelain=v2", "--branch", "--untracked-files=normal"], args);

        // Within the reuse window: the read just made.
        await places.RefreshAsync("/work/shop").WaitAsync(TestTimeouts.Hang);
        Assert.Equal(1, calls);

        // After it: read again.
        time.Advance(ChatPlaces.Reuse + TimeSpan.FromMilliseconds(1));
        await places.RefreshAsync("/work/shop").WaitAsync(TestTimeouts.Hang);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Peek_RunsNoGit_AndGivesTheLastSummaryReadForItsTree()
    {
        var calls = 0;
        var places = new ChatPlaces(FakeRepo, runGit: (_, _, _) => { calls++; return Task.FromResult(Ok("? x\n")); }, gitEnabled: true);

        var before = places.Peek("/work/shop");
        Assert.NotNull(before);
        Assert.Null(before!.Git);
        Assert.Equal(0, calls);

        await places.RefreshAsync("/work/shop");
        var after = places.Peek("/work/shop/src");

        Assert.Equal(1, calls);
        Assert.Equal(new ChatGitSummary(0, 1, null, null), after!.Git);
        Assert.Equal("/work/shop/src", after.Cwd);
    }

    [Fact]
    public void Wire_NamesEveryField_AndSaysUnknownGitAsNull()
    {
        var place = new BeagleTerm.SessionServer.ChatPlace("/w/shop/src", "/w/shop", "shop", "repo:/w/shop", null, "main", true, false, null);

        var json = JsonSerializer.SerializeToElement(place.Wire());

        Assert.Equal("/w/shop/src", json.GetProperty("cwd").GetString());
        Assert.Equal("/w/shop", json.GetProperty("root").GetString());
        Assert.Equal("shop", json.GetProperty("project").GetString());
        Assert.Equal("main", json.GetProperty("branch").GetString());
        Assert.True(json.GetProperty("isLinkedWorktree").GetBoolean());
        Assert.False(json.GetProperty("detached").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("git").ValueKind);

        var known = place with { Git = new ChatGitSummary(3, 1, 2, null) };
        var git = JsonSerializer.SerializeToElement(known.Wire()).GetProperty("git");
        Assert.Equal(3, git.GetProperty("dirty").GetInt32());
        Assert.Equal(1, git.GetProperty("untracked").GetInt32());
        Assert.Equal(2, git.GetProperty("ahead").GetInt32());
        Assert.Equal(JsonValueKind.Null, git.GetProperty("behind").ValueKind);
    }

    [Theory]
    [InlineData("acp.place", """{"sessionId":"s1"}""")]
    [InlineData("process.place", """{"processId":"p1"}""")]
    public void PlaceRequests_AreNeverQueuedBehindATurn(string method, string paramsJson)
    {
        var request = JsonRpcProtocol.TryParseRequest(
            $$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{paramsJson}}}""")!;

        Assert.True(DispatchOrdering.HasPolicy(method));
        Assert.Null(DispatchOrdering.KeyFor(request, authenticated: true));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────────────

    private static RepoIdentity FakeRepo(string? cwd, bool refresh) =>
        cwd is not null && cwd.StartsWith("/work/shop", StringComparison.Ordinal)
            ? new RepoIdentity(RepoIdentityStates.Repo, Root: "/work/shop", MainRoot: "/work/shop", Branch: "main")
            : RepoIdentity.NoRepo;

    private static RepoIdentity RepoOfDisk(string? cwd, bool refresh) => RepoIdentityResolver.Resolve(cwd);

    private static ChatPlaces RealPlaces() => new(RepoOfDisk, gitEnabled: true, budget: TestTimeouts.Hang);

    private static GitCommandResult Ok(string stdout) => new() { ExitCode = 0, Stdout = stdout, Stderr = "" };

    private static string Canonical(string path) => Path.GetFullPath(path).TrimEnd('/', '\\');

    private string NewRepo(string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        Git(dir, "init", "-q");
        Git(dir, "checkout", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
        Git(dir, "add", "a.txt");
        Commit(dir, "first");
        return dir;
    }

    private static void Commit(string dir, string message) =>
        Git(dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "--no-verify", "-m", message);

    /// <summary>Runs a real git command in <paramref name="dir"/>; fails the test if it errors.</summary>
    private static void Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        _ = process.StandardOutput.ReadToEndAsync();
        Assert.True(process.WaitForExit(TestTimeouts.Hang), $"git {string.Join(' ', args)} did not finish");
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {stderr.Result}");
    }
}
