using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.Capabilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Task review's data (SPEC 3.8, B10): <c>git.changesSinceBase</c> is the inventory a review list
/// can trust, <c>git.diffSinceBase</c> the patch of one path. Real git, like the rest of this class,
/// because what is being proven is what git prints — a cap, an orphan branch, a rename record.
/// Part of <see cref="GitWorktreeRpcTests"/> so it runs in the git security suite (<c>tman security</c>).
/// </summary>
public sealed partial class GitWorktreeRpcTests
{
    private const string OutsideTask = "Request is outside its task's worktree";

    /// <summary>A task worktree cut from trunk, bound to <paramref name="taskId"/>.</summary>
    private async Task<string> TaskWorktree(string name, string taskId)
    {
        var path = Wt(name);
        Assert.True((await Ok(GitCapabilityMethods.WorktreeAdd,
            new { cwd = _main, path, branch = "task/" + name, @base = "trunk", taskId })).GetProperty("success").GetBoolean());
        return path;
    }

    private static void Commit(string dir, string message)
    {
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", message);
    }

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static JsonElement Row(JsonElement changes, string path) =>
        changes.GetProperty("files").EnumerateArray().Single(f => f.GetProperty("path").GetString() == path);

    /// <summary>Runs the real git, so a test can act between two of the inventory's listings.</summary>
    private static ProcessRunnerDelegate RealGit(Action<IReadOnlyList<string>>? after = null) => async (command, args, dir, ct) =>
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(command))
        {
            WorkingDirectory = dir!, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct).WaitAsync(TestTimeouts.Hang, ct);
        var result = (await stdout, await stderr, p.ExitCode);
        after?.Invoke(args);
        return result;
    };

    [Fact]
    public async Task TheInventory_ListsCommittedUncommittedRenamedAndUntracked_WithStatusAndCounts()
    {
        File.WriteAllText(Path.Combine(_main, "moved.txt"), "one\ntwo\nthree\nfour\nfive\n");
        Commit(_main, "seed");
        var wt = await TaskWorktree("inv", "task-inv");

        File.WriteAllText(Path.Combine(wt, "added.txt"), "x\ny\n");                  // A, committed
        Commit(wt, "add");
        File.AppendAllText(Path.Combine(wt, "a.txt"), "two\nthree\n");                // M, uncommitted
        Git(wt, "mv", "moved.txt", "renamed.txt");                                     // R, staged
        File.WriteAllBytes(Path.Combine(wt, "blob.bin"), [0, 1, 2, 0, 3]);              // A, binary
        Git(wt, "add", "blob.bin");
        File.WriteAllText(Path.Combine(wt, "loose.txt"), "untracked\n");             // untracked

        var r = await Ok(GitCapabilityMethods.ChangesSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-inv" });

        Assert.Equal("ok", r.GetProperty("result").GetString());
        Assert.Equal(Git(_main, "rev-parse", "trunk").Trim(), r.GetProperty("mergeBase").GetString());
        Assert.Equal("A", Row(r, "added.txt").GetProperty("status").GetString());
        Assert.Equal(2, Row(r, "added.txt").GetProperty("insertions").GetInt32());
        Assert.Equal("M", Row(r, "a.txt").GetProperty("status").GetString());
        Assert.Equal(2, Row(r, "a.txt").GetProperty("insertions").GetInt32());
        Assert.Equal(0, Row(r, "a.txt").GetProperty("deletions").GetInt32());
        var renamed = Row(r, "renamed.txt");
        Assert.Equal("R", renamed.GetProperty("status").GetString());
        Assert.Equal("moved.txt", renamed.GetProperty("oldPath").GetString());
        var blob = Row(r, "blob.bin");
        Assert.True(blob.GetProperty("binary").GetBoolean());
        // No counts for a binary file: the field is left off the wire (the reply omits nulls).
        Assert.False(blob.TryGetProperty("insertions", out _));
        Assert.Equal(new[] { "loose.txt" }, Strings(r.GetProperty("untracked")));

        var totals = r.GetProperty("totals");
        Assert.Equal(4, totals.GetProperty("files").GetInt32());
        Assert.Equal(1, totals.GetProperty("untracked").GetInt32());
        // The totals describe the rows: binary and count-less rows add nothing.
        var rowInsertions = r.GetProperty("files").EnumerateArray()
            .Sum(f => f.TryGetProperty("insertions", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0);
        Assert.Equal(rowInsertions, totals.GetProperty("insertions").GetInt32());
        Assert.Equal(5, r.GetProperty("listed").GetInt32());
        Assert.True(r.GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task APatchLargerThanTheCap_StillListsEveryPath_AndOnlyTheOversizedPatchIsPartial()
    {
        var wt = await TaskWorktree("big", "task-big");
        var big = new StringBuilder();
        var lines = (int)(GitServiceBase.MaxCapturedOutputBytes / 12) + 50_000; // "line 0000000\n" past the cap
        for (var i = 0; i < lines; i++) big.Append("line ").Append(i.ToString("D7")).Append('\n');
        File.WriteAllText(Path.Combine(wt, "big.txt"), big.ToString());
        File.WriteAllText(Path.Combine(wt, "zz-after.txt"), "sorts after the big patch\n");
        Commit(wt, "big");

        var changes = await Ok(GitCapabilityMethods.ChangesSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-big" });
        Assert.Equal(new[] { "big.txt", "zz-after.txt" }, changes.GetProperty("files").EnumerateArray()
            .Select(f => f.GetProperty("path").GetString()!).OrderBy(p => p, StringComparer.Ordinal).ToArray());
        Assert.Equal(lines, Row(changes, "big.txt").GetProperty("insertions").GetInt32());
        Assert.True(changes.GetProperty("complete").GetBoolean());

        // The file whose patch sorts after the cap is reachable, and whole.
        var after = await Ok(GitCapabilityMethods.DiffSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-big", path = "zz-after.txt" });
        Assert.Equal("ok", after.GetProperty("result").GetString());
        Assert.False(after.GetProperty("partial").GetBoolean());
        Assert.Single(after.GetProperty("hunks").EnumerateArray());

        var oversized = await Ok(GitCapabilityMethods.DiffSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-big", path = "big.txt" });
        Assert.Equal("ok", oversized.GetProperty("result").GetString());
        Assert.True(oversized.GetProperty("partial").GetBoolean());
    }

    [Fact]
    public async Task NoSharedHistory_AndAFailedGit_AreDifferentAnswers()
    {
        var wt = await TaskWorktree("lonely", "task-lonely");
        Git(wt, "checkout", "-q", "--orphan", "lonely-root");
        Commit(wt, "a history of its own");

        foreach (var method in new[] { GitCapabilityMethods.ChangesSinceBase, GitCapabilityMethods.DiffSinceBase })
        {
            var unrelated = await Ok(method, new { cwd = wt, @base = "trunk", taskId = "task-lonely", path = "a.txt" });
            Assert.Equal("no-merge-base", unrelated.GetProperty("result").GetString());
            Assert.False(unrelated.TryGetProperty("reason", out _));

            // A base git cannot resolve is a failure, never "no shared history".
            var unknown = await Ok(method, new { cwd = wt, @base = "no-such-ref", taskId = "task-lonely", path = "a.txt" });
            Assert.Equal("git-failed", unknown.GetProperty("result").GetString());
            Assert.Equal(GitSinceBaseFailure.BadRevision, unknown.GetProperty("reason").GetString());
        }
    }

    [Fact]
    public async Task AListingThatFails_IsGitFailed_WithAnAllowlistedReason_NotGitsStderr()
    {
        var real = RealGit();
        var handler = new GitRpcHandler(new GitService((command, args, dir, ct) =>
            args.Contains("--name-status")
                ? Task.FromResult(("", "fatal: secret path /home/someone/.ssh/config", 128))
                : real(command, args, dir, ct)));

        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using (var client = new BeagleTerm.SessionServer.ServerClient(new StreamReader(new MemoryStream()), writer))
        {
            var p = JsonSerializer.Serialize(new { cwd = _main, @base = "trunk" });
            var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{GitCapabilityMethods.ChangesSinceBase}\",\"params\":{p}}}";
            await handler.HandleAsync(GitCapabilityMethods.ChangesSinceBase, client,
                BeagleTerm.Terminal.JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        }
        var text = Encoding.UTF8.GetString(output.ToArray());
        var r = JsonDocument.Parse(text).RootElement.GetProperty("result");
        Assert.Equal("git-failed", r.GetProperty("result").GetString());
        Assert.Equal(GitSinceBaseFailure.ListFailed, r.GetProperty("reason").GetString());
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public async Task AFileChangedBetweenTheListings_GivesOneRow_AndTotalsThatDescribeTheRows()
    {
        File.WriteAllText(Path.Combine(_main, "extra.txt"), "on trunk\n");
        Commit(_main, "extra");
        var wt = await TaskWorktree("race", "task-race");
        File.AppendAllText(Path.Combine(wt, "a.txt"), "two\n");
        var acted = false;
        var service = new GitStatusService(RealGit(after: args =>
        {
            // Between --name-status and --numstat: a.txt grows, and a second tracked file starts to differ.
            if (acted || !args.Contains("--name-status")) return;
            acted = true;
            File.AppendAllText(Path.Combine(wt, "a.txt"), "three\nfour\n");
            File.AppendAllText(Path.Combine(wt, "extra.txt"), "changed late\n");
        }));

        var r = await service.GetChangesSinceBase(wt, "trunk");

        Assert.True(acted);
        Assert.Equal(GitSinceBaseResult.Ok, r.Result);
        var row = Assert.Single(r.Files);
        Assert.Equal("a.txt", row.Path);
        Assert.Equal(1, r.Totals.Files);
        Assert.Equal(row.Insertions, r.Totals.Insertions);
        Assert.Equal(row.Deletions, r.Totals.Deletions);
    }

    [Fact]
    public async Task MoreThanTheListLimit_SaysHowManyCame_AndTotalsCountTheWholeListing()
    {
        // The listings are synthesised (merge-base stays real): committing 2,000+ files costs a
        // minute on Windows, and what is under test is the cap, not git's listing of them.
        var total = GitStatusService.MaxListedPaths + 25;
        var names = Enumerable.Range(0, total).Select(i => $"gen/f{i:D5}.txt").ToArray();
        var nameStatus = string.Concat(names.Select(n => $"M\0{n}\0"));
        var numstat = string.Concat(names.Select(n => $"1\t0\t{n}\0"));
        var real = RealGit();
        var service = new GitStatusService((command, args, dir, ct) =>
            args.Contains("--name-status") ? Task.FromResult((nameStatus, "", 0))
            : args.Contains("--numstat") ? Task.FromResult((numstat, "", 0))
            : args.Contains("--others") ? Task.FromResult(("loose.txt\0", "", 0))
            : real(command, args, dir, ct));

        var r = await service.GetChangesSinceBase(_main, "trunk");

        Assert.Equal(GitSinceBaseResult.Ok, r.Result);
        Assert.Equal(GitStatusService.MaxListedPaths, r.Files.Count);
        Assert.Empty(r.Untracked);
        Assert.Equal(GitStatusService.MaxListedPaths, r.Listed);
        Assert.Equal(total, r.Totals.Files);
        Assert.Equal(total, r.Totals.Insertions);
        Assert.Equal(1, r.Totals.Untracked);
        Assert.True(r.Complete);
    }

    [Fact]
    public async Task ACappedListing_IsIncomplete_AndLosesOnlyItsCutRecord()
    {
        var real = RealGit();
        var record = "M\0gen/some-long-file-name-to-fill-the-listing.txt\0";
        var count = (int)(GitServiceBase.MaxCapturedOutputBytes / record.Length) + 10;
        var huge = string.Concat(Enumerable.Repeat(record, count));
        var service = new GitStatusService((command, args, dir, ct) =>
            args.Contains("--name-status") ? Task.FromResult((huge, "", 0)) : real(command, args, dir, ct));

        var r = await service.GetChangesSinceBase(_main, "trunk");

        Assert.Equal(GitSinceBaseResult.Ok, r.Result);
        Assert.False(r.Complete);
        // Deduplicated by path, so the repeated record is one row: what matters is that the cut tail
        // ("M\0gen/some-lo") did not become a row of its own.
        var row = Assert.Single(r.Files);
        Assert.Equal("gen/some-long-file-name-to-fill-the-listing.txt", row.Path);
    }

    [Fact]
    public void TheZListings_ParseRenamesAndDropAnUnterminatedRecord()
    {
        Assert.Equal(
            new (string, string, string?)[] { ("M", "a.txt", null), ("R", "new.txt", "old.txt"), ("A", "b c.txt", null) },
            GitStatusService.ParseNameStatusZ("M\0a.txt\0R087\0old.txt\0new.txt\0A\0b c.txt\0").ToArray());
        // Cut inside a rename record: the record is not half-reported.
        Assert.Equal(new (string, string, string?)[] { ("M", "a.txt", null) }, GitStatusService.ParseNameStatusZ("M\0a.txt\0R100\0old.txt\0ne").ToArray());

        var counts = GitStatusService.ParseNumstatZ("3\t1\ta.txt\0" + "2\t0\t\0old.txt\0new.txt\0" + "-\t-\tbin.dat\0" + "9\t9\tcut");
        Assert.Equal((3, 1, false), counts["a.txt"]);
        Assert.Equal((2, 0, false), counts["new.txt"]);
        Assert.True(counts["bin.dat"].Binary);
        Assert.False(counts.ContainsKey("old.txt"));
        Assert.False(counts.ContainsKey("cut"));
    }

    [Fact]
    public async Task APathPrefix_NarrowsTheInventory_ToThatSubtree()
    {
        var wt = await TaskWorktree("prefix", "task-prefix");
        Directory.CreateDirectory(Path.Combine(wt, "src", "lib"));
        Directory.CreateDirectory(Path.Combine(wt, "docs"));
        File.WriteAllText(Path.Combine(wt, "src", "lib", "one.ts"), "1\n");
        File.WriteAllText(Path.Combine(wt, "src", "two.ts"), "2\n");
        File.WriteAllText(Path.Combine(wt, "docs", "three.md"), "3\n");
        Commit(wt, "tree");
        File.WriteAllText(Path.Combine(wt, "src", "lib", "new.ts"), "untracked\n");
        File.WriteAllText(Path.Combine(wt, "docs", "new.md"), "untracked\n");

        var r = await Ok(GitCapabilityMethods.ChangesSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-prefix", pathPrefix = "src/lib" });

        Assert.Equal(new[] { "src/lib/one.ts" }, r.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()!).ToArray());
        Assert.Equal(new[] { "src/lib/new.ts" }, Strings(r.GetProperty("untracked")));
        Assert.Equal(1, r.GetProperty("totals").GetProperty("files").GetInt32());

        // Pathspec magic in a prefix is a name, not an instruction: ':(top)' widens nothing.
        var magic = await Ok(GitCapabilityMethods.ChangesSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-prefix", pathPrefix = ":(top)" });
        Assert.Equal(0, magic.GetProperty("totals").GetProperty("files").GetInt32());
        Assert.Equal(0, magic.GetProperty("totals").GetProperty("untracked").GetInt32());
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../main")]
    [InlineData("src/../../main")]
    [InlineData("ROOTED")]
    public async Task APrefixOrPath_OutsideTheWorktree_IsRefused(string path)
    {
        var wt = await TaskWorktree("contain", "task-contain");
        if (path == "ROOTED") path = _main;

        Assert.Equal("'pathPrefix' must be a path inside the worktree",
            Error(await Call(GitCapabilityMethods.ChangesSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-contain", pathPrefix = path })));
        Assert.Equal("'path' must be a path inside the worktree",
            Error(await Call(GitCapabilityMethods.DiffSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-contain", path })));
        Assert.Equal("'oldPath' must be a path inside the worktree",
            Error(await Call(GitCapabilityMethods.DiffSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-contain", path = "a.txt", oldPath = path })));
    }

    [Fact]
    public async Task APrefixThroughALink_IsRefused()
    {
        var wt = await TaskWorktree("linked", "task-linked");
        var link = Path.Combine(wt, "out");
        try { Directory.CreateSymbolicLink(link, _main); }
        catch { return; } // no symlink privilege on this machine; the containment check is pinned by the traversal cases
        Assert.Equal("'pathPrefix' must be a path inside the worktree",
            Error(await Call(GitCapabilityMethods.ChangesSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-linked", pathPrefix = "out" })));
    }

    [Fact]
    public async Task BothReviewRequests_AreHeldToTheTasksOwnWorktree()
    {
        var mine = await TaskWorktree("held-a", "task-held-a");
        var other = await TaskWorktree("held-b", "task-held-b");
        Assert.Equal("ok", (await Ok(GitCapabilityMethods.ChangesSinceBase, new { cwd = mine, @base = "trunk", taskId = "task-held-a" }))
            .GetProperty("result").GetString());

        foreach (var cwd in new[] { _main, other })
        {
            Assert.Equal(OutsideTask, Error(await Call(GitCapabilityMethods.ChangesSinceBase, new { cwd, @base = "trunk", taskId = "task-held-a" })));
            Assert.Equal(OutsideTask, Error(await Call(GitCapabilityMethods.DiffSinceBase, new { cwd, @base = "trunk", taskId = "task-held-a", path = "a.txt" })));
        }
        Assert.Equal(OutsideTask, Error(await Call(GitCapabilityMethods.ChangesSinceBase, new { cwd = mine, @base = "trunk", taskId = "never-bound" })));
    }

    [Fact]
    public async Task APatchRequest_NamesItsPath_AndAPathThatNoLongerDiffersHasNoHunks()
    {
        var wt = await TaskWorktree("one", "task-one");
        Assert.Equal("'path' must be a non-empty string",
            Error(await Call(GitCapabilityMethods.DiffSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-one" })));

        var unchanged = await Ok(GitCapabilityMethods.DiffSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-one", path = "a.txt" });
        Assert.Equal("ok", unchanged.GetProperty("result").GetString());
        Assert.Equal(0, unchanged.GetProperty("hunks").GetArrayLength());
        Assert.False(unchanged.GetProperty("partial").GetBoolean());

        // A rename's patch, when the source is named too, is one rename — not a whole-file add.
        Git(wt, "mv", "a.txt", "b.txt");
        var renamed = await Ok(GitCapabilityMethods.DiffSinceBase, new { cwd = wt, @base = "trunk", taskId = "task-one", path = "b.txt", oldPath = "a.txt" });
        Assert.Equal("a.txt", renamed.GetProperty("oldPath").GetString());
        Assert.Equal(0, renamed.GetProperty("hunks").GetArrayLength());
    }
}
