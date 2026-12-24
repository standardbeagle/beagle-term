using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Worktree and branch RPCs against real git: the cleanup refusals are the feature, so they are
/// proven with real dirty trees, not a faked runner.
/// </summary>
public sealed partial class GitWorktreeRpcTests : IDisposable
{
    private readonly TestTempDir _rootTmp = TestTempDir.Create("wt");
    private string _root => _rootTmp.Path;
    private readonly string _main;
    private readonly GitRpcHandler _handler = new();

    public GitWorktreeRpcTests()
    {
        _main = Path.Combine(_root, "main");
        Directory.CreateDirectory(_main);
        Git(_main, "init", "-q", "-b", "trunk");
        Git(_main, "config", "user.email", "t@example.com");
        Git(_main, "config", "user.name", "t");
        Git(_main, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_main, "a.txt"), "one\n");
        Git(_main, "add", ".");
        Git(_main, "commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            _rootTmp.Dispose();
        }
        catch { /* temp */ }
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git")) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "git did not finish");
        return o;
    }

    private string Wt(string name) => Path.Combine(_root, name);

    private async Task<JsonElement> Call(string method, object p)
    {
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":{JsonSerializer.Serialize(method)},\"params\":{JsonSerializer.Serialize(p)}}}";
        await _handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }

    private async Task<JsonElement> Ok(string method, object p)
    {
        var r = await Call(method, p);
        Assert.False(r.TryGetProperty("error", out var e), e.ToString());
        return r.GetProperty("result");
    }

    private static string? Error(JsonElement r) => r.TryGetProperty("error", out var e) ? e.GetProperty("message").GetString() : null;

    [Fact]
    public async Task TwoTasks_EachShowOnlyTheirOwnDiff_AndRemovingOneLeavesTheOther()
    {
        var a = Wt("task-a"); var b = Wt("task-b");
        Assert.True((await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = a, branch = "task/a", @base = "trunk" })).GetProperty("success").GetBoolean());
        Assert.True((await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = b, branch = "task/b", @base = "trunk" })).GetProperty("success").GetBoolean());

        File.WriteAllText(Path.Combine(a, "only-a.txt"), "a\n"); Git(a, "add", "."); Git(a, "commit", "-q", "-m", "a");
        File.WriteAllText(Path.Combine(b, "only-b.txt"), "b\n"); Git(b, "add", "."); Git(b, "commit", "-q", "-m", "b");
        File.AppendAllText(Path.Combine(b, "a.txt"), "uncommitted\n");

        string Paths(JsonElement d) => string.Join(",", d.GetProperty("files").EnumerateArray()
            .Select(f => f.GetProperty("path").GetString()).OrderBy(x => x));
        Assert.Equal("only-a.txt", Paths(await Ok(GitCapabilityMethods.ChangesSinceBase, new { cwd = a, @base = "trunk" })));
        // Committed AND uncommitted work show, and tracked-file edits count.
        Assert.Equal("a.txt,only-b.txt", Paths(await Ok(GitCapabilityMethods.ChangesSinceBase, new { cwd = b, @base = "trunk" })));

        var list = await Ok(GitCapabilityMethods.WorktreeList, new { cwd = _main });
        Assert.Equal(3, list.GetProperty("worktrees").GetArrayLength());
        Assert.True(list.GetProperty("worktrees")[0].GetProperty("isMain").GetBoolean());

        // Removing clean task A leaves B and main alone.
        var removed = await Ok(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a });
        Assert.True(removed.GetProperty("success").GetBoolean());
        Assert.False(Directory.Exists(a));
        Assert.True(File.Exists(Path.Combine(b, "only-b.txt")));
        Assert.True(File.Exists(Path.Combine(_main, "a.txt")));
    }

    [Fact]
    public async Task ATaskScopedRequest_IsHeldToTheWorktreeTheDaemonBoundToThatTask()
    {
        var a = Wt("bound-a"); var b = Wt("bound-b");
        await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = a, branch = "task/ba", @base = "trunk", taskId = "task-a" });
        await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = b, branch = "task/bb", @base = "trunk" });

        // Its own worktree: fine.
        Assert.True((await Ok(GitCapabilityMethods.Status, new { cwd = a, taskId = "task-a" })).ValueKind == JsonValueKind.Object);
        // The main checkout, another worktree, and a task nobody bound: refused, with a fixed message.
        foreach (var cwd in new[] { _main, b })
            Assert.Equal("Request is outside its task's worktree", Error(await Call(GitCapabilityMethods.Status, new { cwd, taskId = "task-a" })));
        Assert.Equal("Request is outside its task's worktree", Error(await Call(GitCapabilityMethods.Status, new { cwd = a, taskId = "never-bound" })));
        // Ordinary requests keep the wide authority.
        Assert.True((await Ok(GitCapabilityMethods.Status, new { cwd = _main })).ValueKind == JsonValueKind.Object);

        // Once the worktree is removed the binding goes with it.
        await Ok(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a });
        Assert.Equal("Request is outside its task's worktree", Error(await Call(GitCapabilityMethods.Status, new { cwd = _main, taskId = "task-a" })));
    }

    [Fact]
    public void TheRegistry_SurvivesARestart_AndRefusesWhenItsFileIsUnreadable()
    {
        var file = Path.Combine(_root, "bindings.json");
        var first = new TaskWorktreeRegistry(file);
        Assert.True(first.Bind("t1", "/r/one"));
        Assert.False(first.Bind("../x", "/r/two"));

        Assert.True(new TaskWorktreeRegistry(file).TryGetRoot("t1", out var root));
        Assert.Equal("/r/one", root);

        File.WriteAllText(file, "{ not json");
        Assert.False(new TaskWorktreeRegistry(file).TryGetRoot("t1", out _));
    }

    [Fact]
    public async Task RemovingADirtyWorktree_IsRefusedWithWhatWouldBeLost_AndNeedsExactAcknowledgement()
    {
        var a = Wt("dirty");
        await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = a, branch = "task/dirty" });
        File.AppendAllText(Path.Combine(a, "a.txt"), "edit\n");
        File.WriteAllText(Path.Combine(a, "new.txt"), "x");

        var refused = await Ok(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a });
        Assert.True(refused.GetProperty("refused").GetBoolean());
        Assert.Equal(["dirty", "untracked"], refused.GetProperty("wouldLose").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.True(Directory.Exists(a));

        // A partial acknowledgement is a different statement from the one shown.
        var partial = await Ok(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a, acknowledge = new[] { "dirty" } });
        Assert.True(partial.GetProperty("refused").GetBoolean());
        Assert.True(Directory.Exists(a));

        var forced = await Ok(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a, acknowledge = new[] { "dirty", "untracked" } });
        Assert.True(forced.GetProperty("success").GetBoolean());
        Assert.False(Directory.Exists(a));
    }

    [Fact]
    public async Task StatusReportsDirtyUntrackedAndUnpushed_AndAMissingWorktreeIsMissingNotGone()
    {
        var a = Wt("st");
        await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = a, branch = "task/st" });
        File.WriteAllText(Path.Combine(a, "u.txt"), "x");
        File.AppendAllText(Path.Combine(a, "a.txt"), "e\n");
        var s = await Ok(GitCapabilityMethods.WorktreeStatus, new { cwd = _main, path = a });
        Assert.Equal(1, s.GetProperty("dirty").GetInt32());
        Assert.Equal(1, s.GetProperty("untracked").GetInt32());
        Assert.False(s.GetProperty("clean").GetBoolean());

        foreach (var f in Directory.EnumerateFiles(a, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(a, true);
        var gone = await Ok(GitCapabilityMethods.WorktreeStatus, new { cwd = _main, path = a });
        Assert.True(gone.GetProperty("missing").GetBoolean());
        var list = await Ok(GitCapabilityMethods.WorktreeList, new { cwd = _main });
        Assert.Contains(list.GetProperty("worktrees").EnumerateArray(), w => w.GetProperty("missing").GetBoolean());
    }

    [Fact]
    public async Task TheMainWorktree_AndAnUnregisteredDirectory_CanNeverBeRemoved()
    {
        var other = Wt("w2");
        await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = other, branch = "task/w2" });

        // From a linked worktree, the main one is still not removable.
        var main = await Ok(GitCapabilityMethods.WorktreeRemove, new { cwd = other, path = _main });
        Assert.Equal("main-worktree", main.GetProperty("reason").GetString());
        // A worktree cannot remove itself from inside.
        var self = await Ok(GitCapabilityMethods.WorktreeRemove, new { cwd = other, path = other });
        Assert.Equal("current-worktree", self.GetProperty("reason").GetString());

        // A directory git does not list is not a worktree, whatever it holds.
        var stray = Wt("stray"); Directory.CreateDirectory(stray); File.WriteAllText(Path.Combine(stray, "keep"), "x");
        Assert.Contains("not a worktree", Error(await Call(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = stray })));
        Assert.True(File.Exists(Path.Combine(stray, "keep")));
        // ..and traversal into one does not slip through the listing match.
        Assert.NotNull(Error(await Call(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = Path.Combine(other, "..", "stray") })));
        Assert.True(Directory.Exists(stray));
    }

    [Theory]
    [InlineData("--upload-pack=x")]
    [InlineData("-f")]
    [InlineData("a:b")]
    [InlineData("+refs")]
    [InlineData("a b")]
    [InlineData("a..b")]
    [InlineData("x@{1}")]
    public async Task BranchNameInjection_IsRejectedByEveryMethodThatTakesOne(string name)
    {
        Assert.NotNull(Error(await Call(GitCapabilityMethods.BranchCreate, new { cwd = _main, name })));
        Assert.NotNull(Error(await Call(GitCapabilityMethods.BranchDelete, new { cwd = _main, name })));
        Assert.NotNull(Error(await Call(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = Wt("inj"), branch = name })));
        Assert.False(Directory.Exists(Wt("inj")));
    }

    [Theory]
    [InlineData("--exec=evil")]
    [InlineData("-b")]
    public async Task ABaseThatIsAnOption_IsRejected(string baseRef)
    {
        Assert.NotNull(Error(await Call(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = Wt("opt"), branch = "ok", @base = baseRef })));
        Assert.NotNull(Error(await Call(GitCapabilityMethods.BranchCreate, new { cwd = _main, name = "ok2", @base = baseRef })));
        Assert.NotNull(Error(await Call(GitCapabilityMethods.DiffSinceBase, new { cwd = _main, @base = baseRef, path = "a.txt" })));
        Assert.NotNull(Error(await Call(GitCapabilityMethods.ChangesSinceBase, new { cwd = _main, @base = baseRef })));
    }

    [Fact]
    public async Task WorktreePaths_MustBeAbsolute_NewAndOutsideGitMetadata()
    {
        Assert.Contains("absolute", Error(await Call(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = "rel/dir", branch = "r1" })));
        Assert.Contains("absolute", Error(await Call(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = "../escape", branch = "r2" })));
        Assert.Contains("git metadata", Error(await Call(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = Path.Combine(_main, ".git", "hooks-x"), branch = "r3" })));
        Assert.Contains("parent", Error(await Call(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = Path.Combine(_root, "nope", "child"), branch = "r4" })));
        var occupied = Wt("occupied"); Directory.CreateDirectory(occupied); File.WriteAllText(Path.Combine(occupied, "f"), "x");
        Assert.Contains("already contain", Error(await Call(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = occupied, branch = "r5" })));
    }

    [Fact]
    public async Task AWorktreePathThroughALink_IsRefused()
    {
        var real = Wt("real"); Directory.CreateDirectory(real);
        var link = Wt("link");
        try { Directory.CreateSymbolicLink(link, real); }
        catch { return; } // no symlink privilege on this machine; the check itself is also pinned by the parent-link case below
        Assert.Contains("link", Error(await Call(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = Path.Combine(link, "wt"), branch = "l1" })));
        Assert.Contains("link", Error(await Call(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = link, branch = "l2" })));
    }

    [Fact]
    public async Task BranchDelete_RefusesCheckedOutAndUnmerged_UnlessAcknowledged()
    {
        var a = Wt("bd");
        await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = a, branch = "task/bd" });

        // Checked out in another worktree: never, acknowledged or not.
        var checkedOut = await Ok(GitCapabilityMethods.BranchDelete, new { cwd = _main, name = "task/bd", acknowledge = new[] { "unmerged" } });
        Assert.Equal("checked-out", checkedOut.GetProperty("reason").GetString());
        // The branch the requesting worktree is on.
        Assert.Equal("checked-out", (await Ok(GitCapabilityMethods.BranchDelete, new { cwd = _main, name = "trunk" })).GetProperty("reason").GetString());

        File.WriteAllText(Path.Combine(a, "w.txt"), "w"); Git(a, "add", "."); Git(a, "commit", "-q", "-m", "work");
        Assert.True((await Ok(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a })).GetProperty("success").GetBoolean());

        var unmerged = await Ok(GitCapabilityMethods.BranchDelete, new { cwd = _main, name = "task/bd" });
        Assert.Equal("unmerged", unmerged.GetProperty("reason").GetString());
        Assert.Contains("task/bd", Git(_main, "branch", "--list", "task/bd"));

        var done = await Ok(GitCapabilityMethods.BranchDelete, new { cwd = _main, name = "task/bd", acknowledge = new[] { "unmerged" } });
        Assert.True(done.GetProperty("success").GetBoolean());
        Assert.DoesNotContain("task/bd", Git(_main, "branch", "--list", "task/bd"));
    }

    [Fact]
    public async Task BranchCreate_MakesTheBranchAndAMergedBranchDeletesWithoutAcknowledgement()
    {
        Assert.True((await Ok(GitCapabilityMethods.BranchCreate, new { cwd = _main, name = "feature/x", @base = "trunk" })).GetProperty("success").GetBoolean());
        Assert.Contains("feature/x", Git(_main, "branch", "--list", "feature/x"));
        Assert.True((await Ok(GitCapabilityMethods.BranchDelete, new { cwd = _main, name = "feature/x" })).GetProperty("success").GetBoolean());
    }
}
