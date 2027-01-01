using System.Text;
using System.Text.Json;
using System.Diagnostics;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Capabilities;

public sealed class GitRpcHandlerTests
{
    [Fact]
    public void RegistersTheCompleteLegacyGitMessageSurface()
    {
        // 45 migrated legacy operations, the version probe, the 7 worktree/branch methods, the
        // task review inventory (changesSinceBase), and the rebase preview with its draft (history.*).
        Assert.Equal(72, GitRpcHandler.AllMethods.Count);
        Assert.Contains(GitCapabilityMethods.Dag, GitRpcHandler.AllMethods);
        Assert.Equal(GitRpcHandler.AllMethods.Count, GitRpcHandler.AllMethods.Distinct().Count());
        Assert.Contains(GitCapabilityMethods.Status, GitRpcHandler.AllMethods);
        Assert.Contains(GitCapabilityMethods.RebaseEditTodo, GitRpcHandler.AllMethods);
        Assert.Contains(GitCapabilityMethods.CheckoutConflict, GitRpcHandler.AllMethods);
        Assert.Contains(GitCapabilityMethods.Version, GitRpcHandler.AllMethods);
        Assert.Equal(GitRpcHandler.AllMethods, GitRpcHandler.ValidatedMethods);
    }

    [Fact]
    public async Task IsAvailableAsync_IsTrueOnlyWhenGitProbeSucceeds()
    {
        var available = new GitRpcHandler(new GitService(
            (_, _, _, _) => Task.FromResult(("git version 2.51.0", "", 0))));
        var missing = new GitRpcHandler(new GitService(
            (_, _, _, _) => Task.FromResult(("", "not found", 127))));

        Assert.True(await available.IsAvailableAsync(CancellationToken.None));
        Assert.False(await missing.IsAvailableAsync(CancellationToken.None));
    }

    [Fact]
    public async Task IsAvailableAsync_IsFalseWhenStartingGitThrows()
    {
        var handler = new GitRpcHandler(new GitService(
            (_, _, _, _) => throw new InvalidOperationException("not found")));

        Assert.False(await handler.IsAvailableAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Stage_PreservesWorkingDirectoryArgumentsAndFailure()
    {
        string? command = null, cwd = null;
        IReadOnlyList<string>? arguments = null;
        var handler = new GitRpcHandler(new GitService((cmd, args, workDir, _) =>
        {
            command = cmd; arguments = args; cwd = workDir;
            return Task.FromResult(("", "permission denied", 128));
        }));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Stage,
            new GitPathsRequest("/repo", ["a file.txt"]));

        Assert.Equal("git", command);
        Assert.Equal("/repo", cwd);
        Assert.NotNull(arguments);
        Assert.Contains("a file.txt", arguments);
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("Git command failed", result.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RequestCancellation_IsPropagatedToGitRunner()
    {
        var observed = CancellationToken.None;
        var handler = new GitRpcHandler(new GitService((_, _, _, ct) =>
        {
            observed = ct;
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(("", "", 0));
        }));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DispatchAsync(handler, GitCapabilityMethods.Status, new GitCwdRequest("/repo"), cts.Token));
        Assert.Equal(cts.Token, observed);
    }

    [Fact]
    public async Task Status_ParsesPorcelainOutputOnTheServer()
    {
        const string output = "# branch.head main\0# branch.upstream origin/main\0# branch.ab +2 -1\0? new.txt\0";
        var handler = new GitRpcHandler(new GitService((_, args, cwd, _) =>
        {
            Assert.Equal(["status", "--porcelain=v2", "--branch", "-z"], args);
            Assert.Equal("/repo", cwd);
            return Task.FromResult((output, "", 0));
        }));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Status,
            new GitCwdRequest("/repo"));

        Assert.Equal("main", result.GetProperty("branch").GetString());
        Assert.Equal("origin/main", result.GetProperty("trackingBranch").GetString());
        Assert.Equal(2, result.GetProperty("ahead").GetInt32());
        Assert.Equal(1, result.GetProperty("behind").GetInt32());
        Assert.Equal("new.txt", result.GetProperty("untracked")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task Dag_ReturnsTheGraphTheWidgetDraws_WithItsCountAndAllPassedThrough()
    {
        const char sep = '\x1f';
        var output = string.Join(sep, "b".PadRight(40, 'b'), "bbbbbbb", "second", "Ann", "2026-11-25T10:00:00+00:00", "a".PadRight(40, 'a'), "HEAD -> main") + "\n"
                   + string.Join(sep, "a".PadRight(40, 'a'), "aaaaaaa", "first", "Ann", "2026-11-24T10:00:00+00:00", "", "") + "\n";
        IReadOnlyList<string>? seen = null;
        var handler = new GitRpcHandler(new GitService((_, args, _, _) =>
        {
            seen = args;
            return Task.FromResult((output, "", 0));
        }));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Dag, new GitDagRequest("/repo", 20, All: true));

        Assert.NotNull(seen);
        Assert.Contains("--all", seen!);
        Assert.Equal("20", seen![seen.ToList().IndexOf("-n") + 1]);
        var nodes = result.GetProperty("nodes");
        Assert.Equal(2, nodes.GetArrayLength());
        Assert.Equal("second", nodes[0].GetProperty("subject").GetString());
        Assert.Equal(1, result.GetProperty("edges").GetArrayLength());
        Assert.True(result.GetProperty("maxColumns").GetInt32() >= 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public async Task Dag_RefusesACountOutsideTheRange(int count)
    {
        var ran = false;
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
        {
            ran = true;
            return Task.FromResult(("", "", 0));
        }));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            InvokeAsync(handler, GitCapabilityMethods.Dag, new GitDagRequest("/repo", count)));
        Assert.False(ran);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("https://example.invalid/repo.git")]
    [InlineData("ext::helper payload")]
    [InlineData("-oProxyCommand=calc")]
    public async Task RemoteOperations_RejectNonNameTransports(string remote)
    {
        var ranGit = false;
        var git = new GitService((_, _, _, _) =>
        {
            ranGit = true;
            return Task.FromResult(("", "", 0));
        });

        await Assert.ThrowsAsync<ArgumentException>(() => git.Fetch("/repo", remote));
        Assert.False(ranGit);
    }

    [Theory]
    [InlineData(GitCapabilityMethods.CommitDetail, "{\"cwd\":\"/repo\",\"hash\":\"--help\"}")]
    [InlineData(GitCapabilityMethods.CherryPick, "{\"cwd\":\"/repo\",\"hash\":\"-n\"}")]
    [InlineData(GitCapabilityMethods.Merge, "{\"cwd\":\"/repo\",\"branch\":\"-s ours\"}")]
    [InlineData(GitCapabilityMethods.Rebase, "{\"cwd\":\"/repo\",\"onto\":\"HEAD\\nexec calc\"}")]
    [InlineData(GitCapabilityMethods.BisectStart, "{\"cwd\":\"/repo\",\"bad\":\"--no-checkout\",\"good\":\"main\"}")]
    [InlineData(GitCapabilityMethods.Fetch, "{\"cwd\":\"/repo\",\"remote\":\"ext::sh -c calc\"}")]
    [InlineData(GitCapabilityMethods.Pull, "{\"cwd\":\"/repo\",\"remote\":\"https://attacker.invalid/x\"}")]
    [InlineData(GitCapabilityMethods.Push, "{\"cwd\":\"/repo\",\"remote\":\"../outside\"}")]
    [InlineData(GitCapabilityMethods.RebaseEditTodo, "{\"cwd\":\"/repo\",\"entries\":[{\"action\":\"exec\",\"hash\":\"abc\",\"subject\":\"calc\"}]}")]
    [InlineData(GitCapabilityMethods.RebaseEditTodo, "{\"cwd\":\"/repo\",\"entries\":[{\"action\":\"pick\",\"hash\":\"abc\",\"subject\":\"ok\\nexec calc\"}]}")]
    public async Task AdversarialRefsRemotesAndTodoEntries_AreRejectedBeforeAuthorityOrSideEffects(
        string method, string rawParameters)
    {
        var processCalls = 0;
        var authorityCalls = 0;
        var fileCalls = 0;
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) =>
            {
                processCalls++;
                return Task.FromResult(("", "", 0));
            }),
            (_, _, _, _) =>
            {
                fileCalls++;
                return Task.FromResult((true, (string?)null));
            },
            (_, _) =>
            {
                authorityCalls++;
                return Task.FromResult("/repo");
            });

        var response = await DispatchRawAsync(handler, method, rawParameters, CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, processCalls);
        Assert.Equal(0, authorityCalls);
        Assert.Equal(0, fileCalls);
    }

    [Theory]
    [InlineData(GitCapabilityMethods.Push, "{\"cwd\":\"/repo\",\"branch\":\":main\"}")]
    [InlineData(GitCapabilityMethods.Push, "{\"cwd\":\"/repo\",\"branch\":\"+main\"}")]
    [InlineData(GitCapabilityMethods.Push, "{\"cwd\":\"/repo\",\"branch\":\"https://attacker.invalid/x\"}")]
    [InlineData(GitCapabilityMethods.Push, "{\"cwd\":\"/repo\",\"branch\":\"a..b\"}")]
    [InlineData(GitCapabilityMethods.Push, "{\"cwd\":\"/repo\",\"branch\":\"evil\\u0007\"}")]
    [InlineData(GitCapabilityMethods.Pull, "{\"cwd\":\"/repo\",\"branch\":\":main\"}")]
    [InlineData(GitCapabilityMethods.Pull, "{\"cwd\":\"/repo\",\"branch\":\"+main\"}")]
    [InlineData(GitCapabilityMethods.Pull, "{\"cwd\":\"/repo\",\"branch\":\"https://attacker.invalid/x\"}")]
    [InlineData(GitCapabilityMethods.Pull, "{\"cwd\":\"/repo\",\"branch\":\"a..b\"}")]
    public async Task RefspecInjectionInBranch_IsRejectedBeforeGitRuns(string method, string rawParameters)
    {
        var processCalls = 0;
        var authorityCalls = 0;
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) =>
            {
                processCalls++;
                return Task.FromResult(("", "", 0));
            }),
            (_, _, _, _) =>
            {
                processCalls++;
                return Task.FromResult((true, (string?)null));
            },
            (_, _) =>
            {
                authorityCalls++;
                return Task.FromResult("/repo");
            });

        var response = await DispatchRawAsync(handler, method, rawParameters, CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("'branch' is not a valid branch name",
            response.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(0, authorityCalls);
        Assert.Equal(0, processCalls);
    }

    [Fact]
    public async Task NormalBranchName_IsPassedToGitAsAnOpaqueRefspecToken()
    {
        IReadOnlyList<string>? observed = null;
        var handler = new GitRpcHandler(new GitService((_, args, _, _) =>
        {
            observed = args;
            return Task.FromResult(("", "", 0));
        }));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Push,
            new GitPushRequest("/repo", "origin", "feature/foo.Bar", true));

        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal(["push", "--progress", "-u", "--", "origin", "feature/foo.Bar"], observed);
    }

    [Fact]
    public async Task HostileLookingPathsAndCommitMessage_RemainSingleOpaqueArgumentTokens()
    {
        var calls = new List<IReadOnlyList<string>>();
        var git = new GitService((_, args, _, _) =>
        {
            calls.Add(args.ToArray());
            return Task.FromResult(("", "", 0));
        });

        await git.StageFiles("/repo", ["--config", "../../outside file", "name;touch marker"]);
        await git.Commit("/repo", "subject\n$(touch marker); & calc", amend: false);

        Assert.Equal(["add", "--", "--config", "../../outside file", "name;touch marker"], calls[0]);
        Assert.Equal(["commit", "-m", "subject\n$(touch marker); & calc"], calls[1]);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("../../outside.txt")]
    public async Task ResolveFile_EscapeAttemptPerformsNoGitOrFilesystemAction(string path)
    {
        var gitCalls = 0;
        var writeCalls = 0;
        using var rootTmp = TestTempDir.Create("git-resolve-boundary");
        var root = rootTmp.Path;
        try
        {
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) =>
                {
                    gitCalls++;
                    return Task.FromResult(("", "", 0));
                }),
                (_, _, _, _) =>
                {
                    writeCalls++;
                    return Task.FromResult((true, (string?)null));
                },
                (_, _) => Task.FromResult(root));

            var response = await DispatchAsync(handler, GitCapabilityMethods.ResolveFile,
                new GitResolveFileRequest(root, path, "owned"), CancellationToken.None);

            Assert.Equal(JsonRpcProtocol.InvalidParams,
                response.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(0, gitCalls);
            Assert.Equal(0, writeCalls);
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task ConflictFile_RootedAndTraversalPathsCannotReadOutsideWorktree()
    {
        const string secret = "outside-secret";
        using var rootTmp = TestTempDir.Create("git-conflict-root");
        var root = rootTmp.Path;
        using var outsideTmp = TestTempDir.Create("git-conflict-outside");
        var outside = outsideTmp.Path;
        var outsideFile = Path.Combine(outside, "conflict.txt");
        await File.WriteAllTextAsync(outsideFile,
            $"<<<<<<< ours\n{secret}\n=======\ntheirs\n>>>>>>> theirs\n");
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
            (_, _, _, _) => Task.FromResult((true, (string?)null)),
            (_, _) => Task.FromResult(root));

        foreach (var path in new[] { outsideFile, Path.GetRelativePath(root, outsideFile) })
        {
            var response = await DispatchAsync(handler, GitCapabilityMethods.ConflictFile,
                new GitConflictRequest(root, path), CancellationToken.None);

            Assert.Equal(JsonRpcProtocol.InvalidParams,
                response.GetProperty("error").GetProperty("code").GetInt32());
            Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
        }
    }

    [SkippableFact]
    public async Task ConflictFile_SymlinkCannotReadOutsideWorktree()
    {
        const string secret = "linked-outside-secret";
        using var rootTmp = TestTempDir.Create("git-conflict-link-root");
        var root = rootTmp.Path;
        using var outsideTmp = TestTempDir.Create("git-conflict-link-outside");
        var outside = outsideTmp.Path;
        var outsideFile = Path.Combine(outside, "conflict.txt");
        await File.WriteAllTextAsync(outsideFile,
            $"<<<<<<< ours\n{secret}\n=======\ntheirs\n>>>>>>> theirs\n");
        var link = Path.Combine(root, "conflict-link.txt");
        try { File.CreateSymbolicLink(link, outsideFile); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        { Skip.If(true, $"File symlink creation unavailable: {ex.Message}"); }

        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
            (_, _, _, _) => Task.FromResult((true, (string?)null)),
            (_, _) => Task.FromResult(root));

        var response = await DispatchAsync(handler, GitCapabilityMethods.ConflictFile,
            new GitConflictRequest(root, "conflict-link.txt"), CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteContainedFile_OverTheByteCap_IsRefused_AndLeavesTheFileUntouched()
    {
        using var rootTmp = TestTempDir.Create("resolve-cap");
        var root = rootTmp.Path;
        var file = Path.Combine(root, "conflict.txt");
        File.WriteAllText(file, "original");

        // 8 chars, 24 UTF-8 bytes: under the cap in chars, over it in bytes.
        var result = await GitRpcHandler.WriteContainedFile("conflict.txt", root,
            new string('\u20ac', 8), maxBytes: 16, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("original", File.ReadAllText(file));

        var ok = await GitRpcHandler.WriteContainedFile("conflict.txt", root,
            "resolved", maxBytes: 16, CancellationToken.None);
        Assert.True(ok.Success);
        Assert.Equal("resolved", File.ReadAllText(file));
    }

    [SkippableFact]
    public void AnOpenFile_IsWhereItReallyIs_NotWhereTheLinkSays()
    {
        Skip.If(OperatingSystem.IsWindows(), "a link there needs a privilege");
        using var tmp = TestTempDir.Create("git-final-path");
        var real = Directory.CreateDirectory(Path.Combine(tmp.Path, "réal")).FullName;
        File.WriteAllText(Path.Combine(real, "f.txt"), "");
        Directory.CreateSymbolicLink(Path.Combine(tmp.Path, "link"), real);

        using var handle = GitRpcHandler.OpenRegularFile(Path.Combine(tmp.Path, "link", "f.txt"), FileAccess.Read);

        // The temp folder itself is behind a link on macOS.
        Assert.EndsWith($"/{Path.GetFileName(tmp.Path)}/réal/f.txt", GitRpcHandler.GetFinalPath(handle));
    }

    [Fact]
    public async Task WriteContainedFile_MissingTargetDoesNotCreateOutsideOrInsideAuthority()
    {
        using var rootTmp = TestTempDir.Create("git-contained-write-root");
        var root = rootTmp.Path;
        var missing = Path.Combine(root, "missing.txt");
        try
        {
            var result = await GitRpcHandler.WriteContainedFile(
                "missing.txt", root, "must-not-be-created", CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("Failed to write file", result.Error);
            Assert.False(File.Exists(missing));
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task RebaseEditTodo_InALinkedWorktree_WritesTheTodoOfItsOwnGitDirectory()
    {
        using var topTmp = TestTempDir.Create("git-todo-worktree");
        var top = topTmp.Path;
        try
        {
            var worktree = Directory.CreateDirectory(Path.Combine(top, "wt")).FullName;
            var gitDir = Path.Combine(top, "main", ".git", "worktrees", "wt");
            var todo = Path.Combine(Directory.CreateDirectory(Path.Combine(gitDir, "rebase-merge")).FullName, "git-rebase-todo");
            await File.WriteAllTextAsync(todo, "pick old old-subject\n");
            await File.WriteAllTextAsync(Path.Combine(worktree, ".git"), $"gitdir: {gitDir}\n");
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
                (_, _, _, _) => Task.FromResult((true, (string?)null)),
                (_, _) => Task.FromResult(worktree));

            var result = await InvokeAsync(handler, GitCapabilityMethods.RebaseEditTodo,
                new GitRebaseTodoRequest(worktree, [new GitRebaseTodoItem("drop", "abc123", "replacement")]));

            Assert.True(result.GetProperty("success").GetBoolean());
            Assert.Equal("drop abc123 replacement", (await File.ReadAllTextAsync(todo)).TrimEnd('\r', '\n'));
        }
        finally { DeleteTree(top); }
    }

    [Theory]
    [InlineData(GitCapabilityMethods.StashDrop, "drop")]
    [InlineData(GitCapabilityMethods.StashPop, "pop")]
    [InlineData(GitCapabilityMethods.StashApply, "apply")]
    public async Task StashCommand_ActsOnTheStashThatWasShown_WhereverItHasMoved(string method, string verb)
    {
        var acted = new List<string>();
        var handler = StashHandler(acted, "newer", "shown");

        var result = await InvokeAsync(handler, method, new GitIndexRequest("/repo", 0, "shown"));

        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal([$"{verb} stash@{{1}}"], acted);
    }

    [Fact]
    public async Task StashDrop_OfAStashThatIsGone_DropsNothing()
    {
        var acted = new List<string>();
        var handler = StashHandler(acted, "another");

        var result = await InvokeAsync(handler, GitCapabilityMethods.StashDrop, new GitIndexRequest("/repo", 0, "shown"));

        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Contains("no longer in the list", result.GetProperty("error").GetString());
        Assert.Empty(acted);
    }

    /// <summary>A repository holding these stashes, newest first; what is done to them is noted in <paramref name="acted"/>.</summary>
    private static GitRpcHandler StashHandler(List<string> acted, params string[] hashes) => new(
        new GitService((_, args, _, _) =>
        {
            var at = args.ToList().IndexOf("stash");
            if (at < 0) return Task.FromResult(("", "", 0));
            if (args[at + 1] != "list")
            {
                acted.Add(string.Join(' ', args.Skip(at + 1)));
                return Task.FromResult(("", "", 0));
            }
            // The separator is read from the format asked for, so the fake answers what git would.
            var format = args.First(a => a.StartsWith("--format=%H", StringComparison.Ordinal))["--format=".Length..];
            var lines = hashes.Select((h, i) => format.Replace("%H", h).Replace("%gd", $"stash@{{{i}}}")
                .Replace("%gs", $"WIP on main: {h}").Replace("%aI", "2026-01-02T03:04:05+00:00"));
            return Task.FromResult((string.Join('\n', lines) + "\n", "", 0));
        }),
        (_, _, _, _) => Task.FromResult((true, (string?)null)),
        (_, _) => Task.FromResult("/repo"));

    [Theory]
    [InlineData("pick bbb second\npick ccc third\n", true)]
    [InlineData("pick ccc third\n", false)]
    public async Task RebaseEditTodo_SavesOnlyOverThePlanItWasMadeFrom(string planNow, bool saved)
    {
        using var rootTmp = TestTempDir.Create("git-todo-stale");
        var root = rootTmp.Path;
        try
        {
            var state = Directory.CreateDirectory(Path.Combine(root, ".git", "rebase-merge")).FullName;
            var todo = Path.Combine(state, "git-rebase-todo");
            await File.WriteAllTextAsync(todo, planNow);
            var handler = new GitRpcHandler(
                new GitService((_, args, _, _) => Task.FromResult((args.Contains("rev-parse") ? Path.Combine(root, ".git") + "\n" : "", "", 0))),
                (_, _, _, _) => Task.FromResult((true, (string?)null)),
                (_, _) => Task.FromResult(root));

            var result = await InvokeAsync(handler, GitCapabilityMethods.RebaseEditTodo, new GitRebaseTodoRequest(root,
                [new GitRebaseTodoItem("pick", "ccc", "third"), new GitRebaseTodoItem("pick", "bbb", "second")],
                [new GitRebaseTodoItem("pick", "bbb", "second"), new GitRebaseTodoItem("pick", "ccc", "third")]));

            Assert.Equal(saved, result.GetProperty("success").GetBoolean());
            var written = (await File.ReadAllTextAsync(todo)).ReplaceLineEndings("\n");
            Assert.Equal(saved ? "pick ccc third\npick bbb second\n" : planNow, written);
            if (!saved) Assert.Contains("moved on", result.GetProperty("error").GetString());
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task RebaseEditTodo_MissingTargetIsNotCreated()
    {
        using var rootTmp = TestTempDir.Create("git-todo-missing");
        var root = rootTmp.Path;
        try
        {
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
                (_, _, _, _) => Task.FromResult((true, (string?)null)),
                (_, _) => Task.FromResult(root));

            var result = await InvokeAsync(handler, GitCapabilityMethods.RebaseEditTodo,
                new GitRebaseTodoRequest(root,
                    [new GitRebaseTodoItem("pick", "abc123", "subject")]));

            Assert.False(result.GetProperty("success").GetBoolean());
            Assert.False(File.Exists(Path.Combine(root, ".git", "rebase-merge", "git-rebase-todo")));
        }
        finally { DeleteTree(root); }
    }

    [SkippableFact]
    public async Task RebaseEditTodo_SymlinkedStateDirectoryCannotWriteOutsideWorktree()
    {
        const string original = "pick abc123 original\n";
        using var rootTmp = TestTempDir.Create("git-todo-link-root");
        var root = rootTmp.Path;
        using var outsideTmp = TestTempDir.Create("git-todo-link-outside");
        var outside = outsideTmp.Path;
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var link = Path.Combine(root, ".git", "rebase-merge");
        var outsideTodo = Path.Combine(outside, "git-rebase-todo");
        await File.WriteAllTextAsync(outsideTodo, original);
        try { Directory.CreateSymbolicLink(link, outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        { Skip.If(true, $"Directory symlink creation unavailable: {ex.Message}"); }

        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
            (_, _, _, _) => Task.FromResult((true, (string?)null)),
            (_, _) => Task.FromResult(root));

        var result = await InvokeAsync(handler, GitCapabilityMethods.RebaseEditTodo,
            new GitRebaseTodoRequest(root,
                [new GitRebaseTodoItem("drop", "abc123", "replacement")]));

        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal(original, await File.ReadAllTextAsync(outsideTodo));
    }

    [SkippableFact]
    public async Task ResolveFile_SymlinkEscapeInAuthorizedWorktreePerformsNoGitOrWrite()
    {
        using var rootTmp = TestTempDir.Create("git-handler-link-root");
        var root = rootTmp.Path;
        using var outsideTmp = TestTempDir.Create("git-handler-link-outside");
        var outside = outsideTmp.Path;
        var link = Path.Combine(root, "escape");
        try { Directory.CreateSymbolicLink(link, outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        { Skip.If(true, $"Directory symlink creation unavailable: {ex.Message}"); }

        var gitCalls = 0;
        var writeCalls = 0;
        var authorityCalls = 0;
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) =>
            {
                gitCalls++;
                return Task.FromResult(("", "", 0));
            }),
            (_, _, _, _) =>
            {
                writeCalls++;
                return Task.FromResult((true, (string?)null));
            },
            (_, _) =>
            {
                authorityCalls++;
                return Task.FromResult(root);
            });

        var response = await DispatchAsync(handler, GitCapabilityMethods.ResolveFile,
            new GitResolveFileRequest(root, Path.Combine("escape", "owned.txt"), "owned"),
            CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(1, authorityCalls);
        Assert.Equal(0, gitCalls);
        Assert.Equal(0, writeCalls);
        Assert.False(File.Exists(Path.Combine(outside, "owned.txt")));
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".git/hooks/pre-commit")]
    public async Task ResolveFile_RejectsWritesInsideGitMetadata(string path)
    {
        // ResolveFile writes caller-supplied content before `git add`. A path under .git would let
        // the caller set core.fsmonitor (or plant a hook) and get code execution on the next git
        // invocation, so the write must be refused and nothing may touch the filesystem.
        using var rootTmp = TestTempDir.Create("git-resolve-gitdir");
        var root = rootTmp.Path;
        var gitDir = Directory.CreateDirectory(Path.Combine(root, ".git")).FullName;
        var config = Path.Combine(gitDir, "config");
        var hook = Path.Combine(gitDir, "hooks", "pre-commit");
        await File.WriteAllTextAsync(config, "original-config");
        try
        {
            var gitCalls = 0;
            var writeCalls = 0;
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) =>
                {
                    gitCalls++;
                    return Task.FromResult(("", "", 0));
                }),
                (_, _, _, _) =>
                {
                    writeCalls++;
                    return Task.FromResult((true, (string?)null));
                });

            var response = await DispatchAsync(handler, GitCapabilityMethods.ResolveFile,
                new GitResolveFileRequest(root, path, "core.fsmonitor=calc"), CancellationToken.None);

            Assert.Equal(JsonRpcProtocol.InvalidParams,
                response.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(0, writeCalls);
            Assert.Equal(0, gitCalls);
            Assert.Equal("original-config", await File.ReadAllTextAsync(config));
            Assert.False(File.Exists(hook));
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task ResolveFile_RejectsCaseFoldedGitMetadata_OnEveryHost()
    {
        // `.GIT` names the metadata directory on a case-folding host — Windows, and macOS by
        // default, where the OS-based comparison took the case-sensitive branch and let
        // `.GIT/config` through. Git refuses `.git` in any case on every platform; so does this.
        using var rootTmp = TestTempDir.Create("git-resolve-gitdir-case");
        var root = rootTmp.Path;
        var gitDir = Directory.CreateDirectory(Path.Combine(root, ".git")).FullName;
        var config = Path.Combine(gitDir, "config");
        await File.WriteAllTextAsync(config, "original-config");
        try
        {
            var writeCalls = 0;
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
                (_, _, _, _) =>
                {
                    writeCalls++;
                    return Task.FromResult((true, (string?)null));
                });

            var response = await DispatchAsync(handler, GitCapabilityMethods.ResolveFile,
                new GitResolveFileRequest(root, ".GIT/config", "core.fsmonitor=calc"),
                CancellationToken.None);

            Assert.Equal(JsonRpcProtocol.InvalidParams,
                response.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(0, writeCalls);
            Assert.Equal("original-config", await File.ReadAllTextAsync(config));
        }
        finally { DeleteTree(root); }
    }

    /// <summary>
    /// A FIFO in the worktree blocked the open itself — synchronously, before any await — until a
    /// writer appeared, holding the request's chain and a thread-pool thread for good.
    /// </summary>
    [SkippableFact]
    public async Task Conflict_OnAFifo_IsRefusedPromptly_NotHungInOpen()
    {
        Skip.If(OperatingSystem.IsWindows(), "No FIFOs in a Windows directory tree");
        using var rootTmp = TestTempDir.Create("git-conflict-fifo");
        var root = rootTmp.Path;
        var fifo = Path.Combine(root, "pipe.txt");
        try
        {
            using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("mkfifo"), [fifo]) { WorkingDirectory = AppContext.BaseDirectory })!)
                Assert.True(mk.WaitForExit(TestTimeouts.Hang));
            Assert.True(File.Exists(fifo));

            var read = Task.Run(() => GitRpcHandler.ReadContainedFile(root, "pipe.txt", CancellationToken.None));
            var finished = await Task.WhenAny(read, Task.Delay(TestTimeouts.Hang));
            if (finished != read)
            {
                // Release the blocked open so the test host is not left with a stuck thread.
                using var w = new FileStream(fifo, FileMode.Open, FileAccess.Write);
                Assert.Fail("the open blocked on the FIFO");
            }
            await Assert.ThrowsAsync<GitRpcHandler.GitRequestValidationException>(() => read);

            var write = Task.Run(() => GitRpcHandler.WriteContainedFile("pipe.txt", root, "x", CancellationToken.None));
            finished = await Task.WhenAny(write, Task.Delay(TestTimeouts.Hang));
            if (finished != write)
            {
                using var r = new FileStream(fifo, FileMode.Open, FileAccess.Read);
                Assert.Fail("the write open blocked on the FIFO");
            }
            Assert.False((await write).Success);
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task MalformedParameters_AreRefused_WithoutTheSerializersInternals()
    {
        var handler = new GitRpcHandler(new GitService((_, _, _, _) => Task.FromResult(("", "", 0))));

        var response = await DispatchRawAsync(handler, GitCapabilityMethods.ResolveFile,
            "{\"cwd\":{\"nested\":1},\"path\":[1,2]}", CancellationToken.None);

        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        var message = error.GetProperty("message").GetString()!;
        Assert.DoesNotContain("System.", message);
        Assert.DoesNotContain("$.", message);
        Assert.DoesNotContain("Path:", message);
    }

    [Fact]
    public async Task ResolveFile_WritesANormalConflictedWorktreeFile()
    {
        // The metadata rejection must not widen into a blanket refusal of worktree edits.
        using var rootTmp = TestTempDir.Create("git-resolve-normal");
        var root = rootTmp.Path;
        var file = Path.Combine(root, "conflicted.txt");
        await File.WriteAllTextAsync(file, "<<<<<<< ours\n");
        try
        {
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) => Task.FromResult(("", "", 0))));

            var result = await InvokeAsync(handler, GitCapabilityMethods.ResolveFile,
                new GitResolveFileRequest(root, "conflicted.txt", "resolved"));

            Assert.True(result.GetProperty("success").GetBoolean());
            Assert.Equal("resolved", await File.ReadAllTextAsync(file));
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task RebaseEditTodo_WritesTodoInsideGitMetadata()
    {
        // The deliberate carve-out: EditTodo writes .git/rebase-merge/git-rebase-todo through the
        // same contained writer and must keep working after the caller-path rejection lands.
        using var rootTmp = TestTempDir.Create("git-todo-write");
        var root = rootTmp.Path;
        var stateDir = Directory.CreateDirectory(Path.Combine(root, ".git", "rebase-merge")).FullName;
        var todo = Path.Combine(stateDir, "git-rebase-todo");
        await File.WriteAllTextAsync(todo, "pick old old-subject\n");
        try
        {
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) => Task.FromResult(("", "", 0))));

            var result = await InvokeAsync(handler, GitCapabilityMethods.RebaseEditTodo,
                new GitRebaseTodoRequest(root,
                    [new GitRebaseTodoItem("drop", "abc123", "replacement")]));

            Assert.True(result.GetProperty("success").GetBoolean());
            Assert.Equal("drop abc123 replacement",
                (await File.ReadAllTextAsync(todo)).TrimEnd('\r', '\n'));
        }
        finally { DeleteTree(root); }
    }

    [Theory]
    [InlineData(GitCapabilityMethods.Diff, "{\"cwd\":\"/repo\",\"path\":{}}")]
    [InlineData(GitCapabilityMethods.Blame, "{\"cwd\":\"/repo\",\"path\":null}")]
    [InlineData(GitCapabilityMethods.Blame, "{\"cwd\":\"/repo\",\"path\":\"\"}")]
    [InlineData(GitCapabilityMethods.ConflictFile, "{\"cwd\":\"/repo\",\"path\":null}")]
    [InlineData(GitCapabilityMethods.CheckoutConflict, "{\"cwd\":\"/repo\",\"path\":null,\"side\":\"--ours\"}")]
    [InlineData(GitCapabilityMethods.ResolveFile, "{\"cwd\":\"/repo\",\"path\":null,\"content\":\"owned\"}")]
    [InlineData(GitCapabilityMethods.Stage, "{\"cwd\":\"/repo\",\"paths\":null}")]
    [InlineData(GitCapabilityMethods.Stage, "{\"cwd\":\"/repo\",\"paths\":[]}")]
    [InlineData(GitCapabilityMethods.Stage, "{\"cwd\":\"/repo\",\"paths\":[null]}")]
    [InlineData(GitCapabilityMethods.Unstage, "{\"cwd\":\"/repo\",\"paths\":[\"\"]}")]
    [InlineData(GitCapabilityMethods.StageHunk, "{\"cwd\":\"/repo\",\"patch\":null}")]
    [InlineData(GitCapabilityMethods.StageHunk, "{\"cwd\":\"/repo\",\"patch\":\"\"}")]
    public async Task PathAndPatchDtos_RejectMalformedValuesBeforeAuthorityProcessOrFilesystem(
        string method, string rawParameters)
    {
        var processCalls = 0;
        var authorityCalls = 0;
        var fileCalls = 0;
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) =>
            {
                processCalls++;
                return Task.FromResult(("", "", 0));
            }),
            (_, _, _, _) =>
            {
                fileCalls++;
                return Task.FromResult((true, (string?)null));
            },
            (_, _) =>
            {
                authorityCalls++;
                return Task.FromResult("/repo");
            });

        var response = await DispatchRawAsync(handler, method, rawParameters, CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, authorityCalls);
        Assert.Equal(0, processCalls);
        Assert.Equal(0, fileCalls);
    }

    [Theory]
    [InlineData(GitCapabilityMethods.Status, "[]")]
    [InlineData(GitCapabilityMethods.Status, "true")]
    [InlineData(GitCapabilityMethods.Status, "\"string\"")]
    [InlineData(GitCapabilityMethods.Status, "{\"cwd\":null}")]
    [InlineData(GitCapabilityMethods.Push, "{\"cwd\":\"/repo\",\"setUpstream\":\"yes\"}")]
    [InlineData(GitCapabilityMethods.Log, "{\"cwd\":\"/repo\",\"count\":1.5}")]
    [InlineData(GitCapabilityMethods.RebaseEditTodo, "{\"cwd\":\"/repo\",\"entries\":[null]}")]
    public async Task MalformedDtoShapes_ReturnInvalidParamsWithZeroDispatch(string method, string rawParameters)
    {
        var processCalls = 0;
        var authorityCalls = 0;
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) =>
            {
                processCalls++;
                return Task.FromResult(("", "", 0));
            }),
            (_, _, _, _) => throw new InvalidOperationException("file callback must not run"),
            (_, _) =>
            {
                authorityCalls++;
                return Task.FromResult("/repo");
            });

        var response = await DispatchRawAsync(handler, method, rawParameters, CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, authorityCalls);
        Assert.Equal(0, processCalls);
    }

    [Fact]
    public async Task ConcurrentRequests_DoNotMixWorkingDirectoriesOrArguments()
    {
        var observed = new List<(string? Cwd, string Path)>();
        var git = new GitService(async (_, args, cwd, ct) =>
        {
            await Task.Delay(args[^1] == "slow.txt" ? 30 : 1, ct);
            lock (observed) observed.Add((cwd, args[^1]));
            return ("", "", 0);
        });
        var handler = new GitRpcHandler(git, (_, _, _, _) =>
            Task.FromResult((true, (string?)null)), (cwd, _) => Task.FromResult(cwd));

        var responses = await Task.WhenAll(
            DispatchAsync(handler, GitCapabilityMethods.Stage,
                new GitPathsRequest("/repo-a", ["slow.txt"]), CancellationToken.None),
            DispatchAsync(handler, GitCapabilityMethods.Stage,
                new GitPathsRequest("/repo-b", ["fast.txt"]), CancellationToken.None));

        Assert.All(responses, response => Assert.False(response.TryGetProperty("error", out _)));
        Assert.Contains(("/repo-a", "slow.txt"), observed);
        Assert.Contains(("/repo-b", "fast.txt"), observed);
    }

    [Fact]
    public async Task BisectStart_PreservesRevisionGrammarAsDiscreteTokens()
    {
        IReadOnlyList<string>? observed = null;
        var git = new GitService((_, args, _, _) =>
        {
            observed = args;
            return Task.FromResult(("", "", 0));
        });

        await git.StartBisect("/repo", "bad-ref", "good-ref");

        Assert.Equal(["bisect", "start", "bad-ref", "good-ref"], observed);
    }

    [Fact]
    public async Task MissingParameters_ReturnsInvalidParams()
    {
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
            Task.FromResult(("", "", 0))));

        var response = await DispatchAsync(handler, GitCapabilityMethods.Stage, null,
            CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData(GitCapabilityMethods.Status, "{}", "cwd")]
    [InlineData(GitCapabilityMethods.Stage, "{\"cwd\":\"/repo\"}", "paths")]
    [InlineData(GitCapabilityMethods.ResolveFile, "{\"cwd\":\"/repo\"}", "path")]
    [InlineData(GitCapabilityMethods.CheckoutConflict, "{\"cwd\":\"/repo\",\"side\":\"--ours\"}", "path")]
    public async Task OmittedRequiredDtoField_ReturnsInvalidParamsWithoutRunningGit(
        string method, string rawParameters, string missingField)
    {
        var ranGit = false;
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
        {
            ranGit = true;
            return Task.FromResult(("", "", 0));
        }));

        var response = await DispatchRawAsync(handler, method, rawParameters,
            CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains(missingField,
            response.GetProperty("error").GetProperty("message").GetString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.False(ranGit);
    }

    [Theory]
    [InlineData(GitCapabilityMethods.Status, "{\"cwd\":null}")]
    [InlineData(GitCapabilityMethods.Status, "{\"cwd\":\"   \"}")]
    [InlineData(GitCapabilityMethods.Stage, "{\"cwd\":\"/repo\",\"paths\":null}")]
    [InlineData(GitCapabilityMethods.Stage, "{\"cwd\":\"/repo\",\"paths\":[null]}")]
    [InlineData(GitCapabilityMethods.Stage, "{\"cwd\":\"/repo\",\"paths\":[\"\"]}")]
    [InlineData(GitCapabilityMethods.Commit, "{\"cwd\":\"/repo\",\"message\":null}")]
    [InlineData(GitCapabilityMethods.RebaseEditTodo, "{\"cwd\":\"/repo\",\"entries\":null}")]
    [InlineData(GitCapabilityMethods.RebaseEditTodo, "{\"cwd\":\"/repo\",\"entries\":[null]}")]
    [InlineData(GitCapabilityMethods.RebaseEditTodo, "{\"cwd\":\"/repo\",\"entries\":[{\"action\":null,\"hash\":\"abc\",\"subject\":\"s\"}]}")]
    public async Task ExplicitNullOrEmptyRequiredValue_ReturnsInvalidParamsWithoutRunningGit(
        string method, string rawParameters)
    {
        var ranGit = false;
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
        {
            ranGit = true;
            return Task.FromResult(("", "", 0));
        }));

        var response = await DispatchRawAsync(handler, method, rawParameters,
            CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(ranGit);
    }

    [Theory]
    [InlineData(GitCapabilityMethods.CommitDetail, "{\"cwd\":\"/repo\",\"hash\":\"--help\"}")]
    [InlineData(GitCapabilityMethods.BisectStart, "{\"cwd\":\"/repo\",\"bad\":\"bad\\nref\",\"good\":\"main\"}")]
    [InlineData(GitCapabilityMethods.Push, "{\"cwd\":\"/repo\",\"remote\":\"https://attacker/repo\"}")]
    [InlineData(GitCapabilityMethods.RebaseEditTodo, "{\"cwd\":\"/repo\",\"entries\":[{\"action\":\"exec\",\"hash\":\"abc\",\"subject\":\"calc\"}]}")]
    [InlineData(GitCapabilityMethods.RebaseEditTodo, "{\"cwd\":\"/repo\",\"entries\":[{\"action\":\"pick\",\"hash\":\"abc\",\"subject\":\"line\\nexec calc\"}]}")]
    [InlineData(GitCapabilityMethods.HistoryApply, "{\"cwd\":\"/repo\",\"head\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"ontoHash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"version\":1,\"stack\":[null]}")]
    [InlineData(GitCapabilityMethods.HistoryApply, "{\"cwd\":\"/repo\",\"head\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"ontoHash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"version\":1,\"stack\":[{\"name\":\"\",\"from\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}]}")]
    [InlineData(GitCapabilityMethods.HistoryApply, "{\"cwd\":\"/repo\",\"head\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"ontoHash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"version\":1,\"stack\":[{\"name\":\"x\",\"from\":\"main\"}]}")]
    [InlineData(GitCapabilityMethods.HistoryApply, "{\"cwd\":\"/repo\",\"head\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"ontoHash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"version\":1,\"stack\":[{\"name\":\"x\",\"from\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"},{\"name\":\"x\",\"from\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}]}")]
    public async Task SemanticValidation_PrecedesAuthorityAndSideEffects(string method, string rawParameters)
    {
        var authorized = false;
        var ranGit = false;
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) => { ranGit = true; return Task.FromResult(("", "", 0)); }),
            (_, _, _, _) => throw new InvalidOperationException("file write must not run"),
            (_, _) => { authorized = true; return Task.FromResult("/repo"); });

        var response = await DispatchRawAsync(handler, method, rawParameters, CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(authorized);
        Assert.False(ranGit);
    }

    [Fact]
    public async Task BasicCommandFailure_HasExactLegacyShape()
    {
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
            Task.FromResult(("ignored", "denied", 1))));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Stage,
            new GitPathsRequest("/repo", ["file.txt"]));

        Assert.Equal(["success", "error"], result.EnumerateObject().Select(p => p.Name));
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("Git command failed", result.GetProperty("error").GetString());
    }

    [Fact]
    public async Task BisectCommandFailure_HasErrorOnlyLegacyShape()
    {
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
            Task.FromResult(("", "bad revision", 1))));

        var result = await InvokeAsync(handler, GitCapabilityMethods.BisectStart,
            new GitBisectStartRequest("/repo", "bad", "good"));

        Assert.Equal(["error"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Git command failed", result.GetProperty("error").GetString());
    }

    [Fact]
    public async Task OutputCommandFailure_OmitsLegacyNullOutput()
    {
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
            Task.FromResult(("ignored", "rejected", 1))));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Push,
            new GitPushRequest("/repo"));

        Assert.Equal(["success", "error"], result.EnumerateObject().Select(p => p.Name));
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.False(result.TryGetProperty("output", out _));
        Assert.Equal("Git command failed", result.GetProperty("error").GetString());
    }

    [Fact]
    public async Task OutputCommandSuccess_PreservesEmptyLegacyOutput()
    {
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
            Task.FromResult(("", "", 0))));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Commit,
            new GitCommitRequest("/repo", "message"));

        Assert.Equal(["success", "output"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal("", result.GetProperty("output").GetString());
    }

    [Fact]
    public async Task BasicCommandFailure_PreservesEmptyLegacyError()
    {
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
            Task.FromResult(("", "", 1))));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Stage,
            new GitPathsRequest("/repo", ["file.txt"]));

        Assert.True(result.TryGetProperty("error", out var error));
        Assert.Equal("Git command failed", error.GetString());
    }

    [Fact]
    public async Task InternalException_DoesNotDiscloseHostDetails()
    {
        const string secret = @"C:\Users\customer\private-repository";
        var handler = new GitRpcHandler(new GitService(
            (_, _, _, _) => throw new InvalidOperationException($"Access denied: {secret}")));

        var response = await DispatchAsync(handler, GitCapabilityMethods.Status,
            new GitCwdRequest("/repo"), CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InternalError,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("Git request failed",
            response.GetProperty("error").GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitFailure_DoesNotDiscloseStdoutOrStderr()
    {
        const string secret = "/home/customer/private-repository";
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
            Task.FromResult(($"stdout: {secret}", $"stderr: {secret}", 128))));

        var result = await InvokeAsync(handler, GitCapabilityMethods.CherryPick,
            new GitRefRequest("/repo", "abc123"));

        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("", result.GetProperty("output").GetString());
        Assert.Equal("Git command failed", result.GetProperty("error").GetString());
        Assert.DoesNotContain(secret, result.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileWriteFailure_DoesNotDiscloseCallbackError()
    {
        const string secret = "/srv/customer/private-repository";
        using var rootTmp = TestTempDir.Create("git-write-disclosure");
        var root = rootTmp.Path;
        try
        {
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
                (_, _, _, _) => Task.FromResult<(bool Success, string? Error)>((false, $"Cannot write {secret}")),
                (_, _) => Task.FromResult(root));

            var result = await InvokeAsync(handler, GitCapabilityMethods.ResolveFile,
                new GitResolveFileRequest(root, "file.txt", "content"));

            Assert.False(result.GetProperty("success").GetBoolean());
            Assert.Equal("Failed to write file", result.GetProperty("error").GetString());
            Assert.DoesNotContain(secret, result.GetRawText(), StringComparison.Ordinal);
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task GitArgumentException_DoesNotMasqueradeAsPublicValidation()
    {
        const string secret = "/home/customer/private-git-error";
        var handler = new GitRpcHandler(new GitService(
            (_, _, _, _) => throw new ArgumentException(secret)));

        var response = await DispatchAsync(handler, GitCapabilityMethods.Status,
            new GitCwdRequest("/repo"), CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InternalError,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("Git request failed",
            response.GetProperty("error").GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallbackJsonException_DoesNotMasqueradeAsPublicValidation()
    {
        const string secret = "/home/customer/private-json-error";
        var handler = new GitRpcHandler(new GitService(
            (_, _, _, _) => throw new JsonException(secret)));

        var response = await DispatchAsync(handler, GitCapabilityMethods.Status,
            new GitCwdRequest("/repo"), CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InternalError,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("Git request failed",
            response.GetProperty("error").GetProperty("message").GetString());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorityArgumentException_DoesNotMasqueradeAsPublicValidation()
    {
        const string secret = "/srv/customer/private-authority-error";
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
            (_, _, _, _) => Task.FromResult((true, (string?)null)),
            // Explicitly the root-only seam: a throwing lambda has no return type of its own, so
            // it is ambiguous between that overload and the detailed-authority one.
            (Func<string, CancellationToken, Task<string>>)((_, _) => throw new ArgumentException(secret)));

        var response = await DispatchAsync(handler, GitCapabilityMethods.Status,
            new GitCwdRequest("/repo"), CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InternalError,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileWriteArgumentException_DoesNotMasqueradeAsPublicValidation()
    {
        const string secret = "/srv/customer/private-write-error";
        using var rootTmp = TestTempDir.Create("git-write-exception");
        var root = rootTmp.Path;
        try
        {
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
                (_, _, _, _) => throw new ArgumentException(secret),
                (_, _) => Task.FromResult(root));

            var response = await DispatchAsync(handler, GitCapabilityMethods.ResolveFile,
                new GitResolveFileRequest(root, "file.txt", "content"), CancellationToken.None);

            Assert.Equal(JsonRpcProtocol.InternalError,
                response.GetProperty("error").GetProperty("code").GetInt32());
            Assert.DoesNotContain(secret, response.GetRawText(), StringComparison.Ordinal);
        }
        finally { DeleteTree(root); }
    }

    [Theory]
    [InlineData("rev-parse", "was not found")] // our own words, which name what to do
    [InlineData("rebase", "Git command failed")] // git's words, which never reach a client
    public async Task Rebase_SendsOurOwnRefusal_AndNeverGitsStderr(string failing, string expected)
    {
        using var rootTmp = TestTempDir.Create("git-rebase-refusal");
        var handler = new GitRpcHandler(new GitService((_, args, _, _) => Task.FromResult(
            args.Contains(failing) ? ("", "fatal: PRIVATE detail", 1)
            : args.Contains("rev-parse") ? (rootTmp.Path, "", 0) : ("", "", 0))));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Rebase,
            new { cwd = rootTmp.Path, onto = "main", interactive = false });

        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Contains(expected, result.GetProperty("error").GetString());
        Assert.DoesNotContain("PRIVATE", result.GetRawText());
    }

    [Fact]
    public async Task RebaseContinue_HasExactLegacyShapeAndCompletionFlag()
    {
        using var rootTmp = TestTempDir.Create("git-rebase-complete");
        var root = rootTmp.Path;
        try
        {
            var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
                Task.FromResult(("continued", "", 0))));

            var result = await InvokeAsync(handler, GitCapabilityMethods.RebaseContinue,
                new GitCwdRequest(root));

            Assert.Equal(["success", "output", "rebaseComplete"],
                result.EnumerateObject().Select(p => p.Name));
            Assert.True(result.GetProperty("success").GetBoolean());
            Assert.True(result.GetProperty("rebaseComplete").GetBoolean());
        }
        finally { DeleteTree(root); }
    }

    [Theory]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task NonStringCwd_ReturnsInvalidParamsWithoutGitOrFileMutation(string rawCwd)
    {
        var ranGit = false;
        var wroteFile = false;
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) => { ranGit = true; return Task.FromResult(("", "", 0)); }),
            (_, _, _, _) => { wroteFile = true; return Task.FromResult((true, (string?)null)); },
            (Func<string, CancellationToken, Task<string>>)((_, _) => throw new InvalidOperationException("authority must not run")));

        var response = await DispatchRawAsync(handler, GitCapabilityMethods.ResolveFile,
            $"{{\"cwd\":{rawCwd},\"path\":\"file.txt\",\"content\":\"content\"}}",
            CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(ranGit);
        Assert.False(wroteFile);
    }

    [Theory]
    [InlineData(GitCapabilityMethods.Log, 0)]
    [InlineData(GitCapabilityMethods.Log, 501)]
    [InlineData(GitCapabilityMethods.Reflog, -1)]
    [InlineData(GitCapabilityMethods.Reflog, 10000)]
    public async Task LogCounts_RequireSensiblePositiveBound(string method, int count)
    {
        var ranGit = false;
        var handler = new GitRpcHandler(new GitService((_, _, _, _) =>
        {
            ranGit = true;
            return Task.FromResult(("", "", 0));
        }));

        var response = await DispatchAsync(handler, method,
            new GitCountRequest("/repo", count), CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(ranGit);
    }

    [Fact]
    public async Task ResolveFile_WritesProvidedContentBeforeStaging()
    {
        var calls = new List<string>();
        var git = new GitService((_, args, cwd, _) =>
        {
            calls.Add($"git:{string.Join(' ', args)}");
            Assert.Equal("/repo", cwd);
            return Task.FromResult(("", "", 0));
        });
        var handler = new GitRpcHandler(git, (path, cwd, content, _) =>
        {
            calls.Add("write");
            Assert.Equal("conflicted.txt", path);
            Assert.Equal("/repo", cwd);
            Assert.Equal("resolved", content);
            return Task.FromResult((true, (string?)null));
        });

        var result = await InvokeAsync(handler, GitCapabilityMethods.ResolveFile,
            new GitResolveFileRequest("/repo", "conflicted.txt", "resolved"));

        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal("write", calls[0]);
        Assert.StartsWith("git:add", calls[1]);
    }

    [Fact]
    public async Task TrustedCwd_IsCanonicalizedBeforeGitDispatch()
    {
        using var rootTmp = TestTempDir.Create("git-authority");
        var root = rootTmp.Path;
        try
        {
            var requested = Path.Combine(root, ".", "child", "..");
            string? observed = null;
            var handler = new GitRpcHandler(
                new GitService((_, _, cwd, _) => { observed = cwd; return Task.FromResult(("", "", 0)); }),
                (_, _, _, _) => Task.FromResult((true, (string?)null)),
                (cwd, _) => Task.FromResult(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd))));

            await InvokeAsync(handler, GitCapabilityMethods.Status, new GitCwdRequest(requested));

            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), observed);
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task ProductionAuthority_CanonicalizesARealGitWorktree()
    {
        using var rootTmp = TestTempDir.Create("git-real-authority");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;

            var actual = await GitRpcHandler.AuthorizeCwd(new GitService(),
                Path.Combine(child, "..", "child", "."), CancellationToken.None);

            // The authority is the worktree ROOT, not the requesting subdirectory: porcelain
            // paths are root-relative and stage/unstage run against this cwd.
            AssertSamePath(root, actual);
        }
        finally { DeleteTree(root); }
    }

    [SkippableFact]
    public async Task HistoryPreview_AnswersFromASubdirectory_AndSaysWhyItCannot()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var rootTmp = TestTempDir.Create("git-history");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
            var handler = ProductionAuthorityHandler((_, _, _, _) => throw new InvalidOperationException("not this service"));

            var result = await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(child));

            Assert.Equal(HistoryPreviewRefusal.NoCommits, result.GetProperty("refusal").GetString());
        }
        finally { DeleteTree(root); }
    }

    [SkippableFact]
    public async Task HistoryApply_DoesTheDraftOnScreen_ForgetsIt_AndGoesBack()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var rootTmp = TestTempDir.Create("git-history-apply");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            RunGit(root, "config user.name T");
            RunGit(root, "config user.email t@example.com");
            RunGit(root, "config commit.gpgsign false");
            foreach (var name in new[] { "base", "one", "two" }) RunGit(root, $"commit -q --allow-empty -m {name}");
            var handler = ProductionAuthorityHandler((_, _, _, _) => throw new InvalidOperationException("not this service"));
            async Task<JsonElement> Look() => await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(root, "HEAD~2"));
            var before = await Look();
            var branch = before.GetProperty("branch").GetString();
            var head = before.GetProperty("head").GetString()!;
            var ontoHash = before.GetProperty("ontoHash").GetString()!;
            var hashes = before.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("hash").GetString()!).ToArray();
            var saved = await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit,
                new GitHistoryEditRequest(root, 0, "Other way round", [[hashes[1]], [hashes[0]]], [], branch));
            var version = saved.GetProperty("draft").GetProperty("version").GetInt64();
            var apply = new GitHistoryApplyRequest(root, head, ontoHash, version, ontoHash);

            var unknown = await InvokeAsync(handler, GitCapabilityMethods.HistoryApply, apply with { Stack = [new("no-such-branch", head)] });
            Assert.Equal((HistoryApplyRefusal.StackChanged, "no-such-branch"), (unknown.GetProperty("refusal").GetString(), unknown.GetProperty("message").GetString()));
            var stale = await InvokeAsync(handler, GitCapabilityMethods.HistoryApply, apply with { Version = version - 1 });
            var applied = await InvokeAsync(handler, GitCapabilityMethods.HistoryApply, apply);
            var after = await Look();
            var list = await InvokeAsync(handler, GitCapabilityMethods.HistoryRestorePoints, new GitCwdRequest(root));
            var back = await InvokeAsync(handler, GitCapabilityMethods.HistoryGoBack,
                new GitHistoryGoBackRequest(root, applied.GetProperty("restorePoint").GetString()!, applied.GetProperty("after").GetString()!));

            Assert.True(before.GetProperty("canApply").GetBoolean());
            Assert.Equal(HistoryApplyRefusal.DraftChanged, stale.GetProperty("refusal").GetString());
            Assert.Equal(["two", "one"], after.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("subject").GetString()));
            Assert.Empty(after.GetProperty("draft").GetProperty("versions").EnumerateArray());
            Assert.True(after.GetProperty("draft").GetProperty("version").GetInt64() > version);
            var point = Assert.Single(list.GetProperty("points").EnumerateArray());
            Assert.Equal((true, true, applied.GetProperty("restorePoint").GetString(), head),
                (list.GetProperty("canGoBack").GetBoolean(), point.GetProperty("sameFiles").GetBoolean(),
                    point.GetProperty("name").GetString(), point.GetProperty("hash").GetString()));
            var forget = new GitHistoryForgetRequest(root, point.GetProperty("name").GetString()!, head);
            // After going back every commit of it is on the branch again, so a number too low is none.
            Assert.False((await InvokeAsync(handler, GitCapabilityMethods.HistoryForget, forget with { OnlyHere = -1 })).GetProperty("success").GetBoolean());
            Assert.True((await InvokeAsync(handler, GitCapabilityMethods.HistoryForget, forget with { OnlyHere = 0 })).GetProperty("success").GetBoolean());
            Assert.False((await InvokeAsync(handler, GitCapabilityMethods.HistoryForget, forget)).GetProperty("success").GetBoolean());
            Assert.Equal(head, back.GetProperty("after").GetString());
            Assert.Equal(head, (await Look()).GetProperty("head").GetString());
            foreach (var bad in new[] { "HEAD", "--output=x" })
            {
                var refused = await DispatchAsync(handler, GitCapabilityMethods.HistoryApply, apply with { Head = bad }, CancellationToken.None);
                Assert.Equal(-32602, refused.GetProperty("error").GetProperty("code").GetInt32());
            }
        }
        finally { DeleteTree(root); }
    }

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task HistoryTest_RunsInTerminalsOfTheDaemon_OnEachCommitOfTheResult_AndStops()
    {
        using var repo = new ScratchRepo("git-history-test");
        var one = repo.Commit("One", ("one.txt", "1\n"));
        var two = repo.Commit("Two", ("two.txt", "2\n"), ("fails.cmd", "@exit /b 3\n"));
        await using var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var handler = server.GitForTests;
        await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, new GitHistoryEditRequest(repo.Path, 0, "Reorder", [[two], [one]], [], "feature"));
        var look = await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(repo.Path, "main"));
        Assert.True(look.GetProperty("canTest").GetBoolean());
        string[] trees = [.. look.GetProperty("resultCommits").EnumerateArray().Select(c => c.GetProperty("tree").GetString()!)];
        var test = new GitHistoryTestRequest(repo.Path, look.GetProperty("head").GetString()!, look.GetProperty("ontoHash").GetString()!,
            look.GetProperty("draft").GetProperty("version").GetInt64(), "git grep -q 1", Onto: "main");
        async Task<JsonElement> Until(string command, string phase)
        {
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (true)
            {
                var now = await InvokeAsync(handler, GitCapabilityMethods.HistoryTestResults, new GitHistoryTestResultsRequest(repo.Path, command, trees, Branch: "feature"));
                if (now.GetProperty("run") is var run && run.GetProperty("phase").GetString() == phase
                    && (phase == "done" || run.TryGetProperty("processId", out _))) return now;
                Assert.True(DateTime.UtcNow < deadline, now.ToString());
                await Task.Delay(50);
            }
        }

        Assert.True((await InvokeAsync(handler, GitCapabilityMethods.HistoryTest, test)).GetProperty("started").GetBoolean());
        var done = await Until("git grep -q 1", "done");

        Assert.False(done.GetProperty("run").TryGetProperty("problem", out var problem), problem.ToString());
        Assert.Equal([(trees[0], "failed-verdict"), (trees[1], "passed")],
            done.GetProperty("results").EnumerateArray().Select(r => (r.GetProperty("tree").GetString()!, r.GetProperty("outcome").GetString()!)));

        // Quotes reach the command, and one that is not there is no failed test.
        const string quoted = "git grep -q -e \"no such words\" --or -e 1";
        await InvokeAsync(handler, GitCapabilityMethods.HistoryTest, test with { Command = quoted });
        Assert.Equal(["failed-verdict", "passed"], (await Until(quoted, "done")).GetProperty("results").EnumerateArray().Select(r => r.GetProperty("outcome").GetString()));
        await InvokeAsync(handler, GitCapabilityMethods.HistoryTest, test with { Command = "no-such-program-here" });
        Assert.All((await Until("no-such-program-here", "done")).GetProperty("results").EnumerateArray(), r => Assert.Equal("infra-failed", r.GetProperty("outcome").GetString()));

        if (OperatingSystem.IsWindows())
        {
            // As npm is one: cmd.exe's own && takes this for a success.
            await InvokeAsync(handler, GitCapabilityMethods.HistoryTest, test with { Command = "fails.cmd" });
            Assert.All((await Until("fails.cmd", "done")).GetProperty("results").EnumerateArray(), r => Assert.Equal(3, r.GetProperty("exitCode").GetInt32()));
        }

        // On another version of the draft than the one on screen, nothing runs.
        await InvokeAsync(handler, GitCapabilityMethods.HistoryTest, test with { Version = 7, Command = "git --version" });
        Assert.Equal("changed", (await Until("git --version", "done")).GetProperty("run").GetProperty("problem").GetString());

        var longOne = OperatingSystem.IsWindows() ? "ping -n 600 127.0.0.1" : "sleep 600";
        await InvokeAsync(handler, GitCapabilityMethods.HistoryTest, test with { Command = longOne });
        var process = (await Until(longOne, "running")).GetProperty("run").GetProperty("processId").GetString()!;
        Assert.Contains(server.ProcessHandlerForTests.LiveProcesses(), p => p.Id == process);
        Assert.True((await InvokeAsync(handler, GitCapabilityMethods.HistoryTestStop, new GitHistoryTestStopRequest(repo.Path, "feature"))).GetProperty("stopped").GetBoolean());
        var stopped = await Until(longOne, "done");
        Assert.Equal("stopped", stopped.GetProperty("run").GetProperty("problem").GetString());
        Assert.Empty(stopped.GetProperty("results").EnumerateArray());
        Assert.DoesNotContain(server.ProcessHandlerForTests.LiveProcesses(), p => p.Id == process);

        // Applied, the draft is over, and the run with it.
        Assert.False((await InvokeAsync(handler, GitCapabilityMethods.HistoryApply, new GitHistoryApplyRequest(repo.Path, test.Head, test.OntoHash, test.Version, "main")))
            .TryGetProperty("refusal", out var refusal), refusal.ToString());
        Assert.False((await InvokeAsync(handler, GitCapabilityMethods.HistoryTestResults, new GitHistoryTestResultsRequest(repo.Path, longOne, trees, Branch: "feature")))
            .TryGetProperty("run", out _));
    }

    [SkippableFact]
    public async Task HistoryPush_IsOfferedWhileTheDraftHasNoEdits_AndPushesThat()
    {
        using var repo = new ScratchRepo("git-history-push");
        repo.Commit("One", ("one.txt", "1\n"));
        repo.Commit("Two", ("two.txt", "2\n"));
        repo.Git("init", "-q", "--bare", repo.Beside("origin.git"));
        repo.Git("remote", "add", "origin", repo.Beside("origin.git"));
        repo.Git("push", "-q", "origin", "main", "feature");
        repo.Git("commit", "-q", "--amend", "-m", "Two, said better");
        var handler = ProductionAuthorityHandler((_, _, _, _) => throw new InvalidOperationException("not this service"));
        async Task<JsonElement> Look() => await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(repo.Path, "main"));

        var look = await Look();
        var copy = look.GetProperty("remoteCopy");
        var push = new GitHistoryPushRequest(repo.Path, "feature", look.GetProperty("head").GetString()!,
            copy.GetProperty("name").GetString()!, copy.GetProperty("tip").GetString()!);
        var hashes = look.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("hash").GetString()!).ToArray();
        await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, new GitHistoryEditRequest(repo.Path, 0, "Fold", [hashes], [], "feature"));
        Assert.False((await Look()).TryGetProperty("remoteCopy", out _));

        foreach (var bad in new[] { push with { Branch = "+feature" }, push with { Head = "HEAD" }, push with { Tip = "" } })
        {
            var refused = await DispatchAsync(handler, GitCapabilityMethods.HistoryPush, bad, CancellationToken.None);
            Assert.Equal(-32602, refused.GetProperty("error").GetProperty("code").GetInt32());
        }
        Assert.False((await InvokeAsync(handler, GitCapabilityMethods.HistoryPush, push)).TryGetProperty("refusal", out _));
        Assert.Equal(push.Head, repo.Git("--git-dir", repo.Beside("origin.git"), "rev-parse", "refs/heads/feature"));
    }

    [SkippableFact]
    public async Task ARememberedAnswer_IsUsedFromApplyOn_UntilItIsForgotten()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var rootTmp = TestTempDir.Create("git-history-remember");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            foreach (var setting in new[] { "user.name T", "user.email t@example.com", "commit.gpgsign false", "core.autocrlf false" })
                RunGit(root, "config " + setting);
            void Commit(string text)
            {
                File.WriteAllText(Path.Combine(root, "a.txt"), text + "\n");
                RunGit(root, "add a.txt");
                RunGit(root, $"commit -q -m {text}");
            }
            Commit("start");
            RunGit(root, "branch base");
            Commit("mine");
            RunGit(root, "checkout -q -b work");
            RunGit(root, "checkout -q base");
            Commit("theirs");
            RunGit(root, "checkout -q work");
            var handler = ProductionAuthorityHandler((_, _, _, _) => throw new InvalidOperationException("not this service"));
            async Task<JsonElement> Look(bool remembers = true, string? at = null) =>
                await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(at ?? root, "base", remembers));
            // The wire leaves out what is null.
            static string? Text(JsonElement of, string name) => of.TryGetProperty(name, out var value) ? value.GetString() : null;
            JsonElement Row(JsonElement preview) => Assert.Single(preview.GetProperty("rows").EnumerateArray());
            async Task Answer(string take, bool? remember, bool drop = false)
            {
                var now = await Look();
                var row = Row(now);
                var about = row.GetProperty("questions").EnumerateArray().Concat(row.GetProperty("answered").EnumerateArray()).Single();
                string? Name(string side) => Text(about, side);
                var saved = await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, new GitHistoryEditRequest(
                    root, now.GetProperty("draft").GetProperty("version").GetInt64(), take,
                    drop ? [] : [[row.GetProperty("hash").GetString()!]], drop ? [row.GetProperty("hash").GetString()!] : [], "work", null,
                    [new GitHistoryAnswer("a.txt", Name("base"), Name("belowHash"), Name("commitHash"), take, take == "text" ? "both\n" : null, remember)]));
                Assert.True(saved.GetProperty("accepted").GetBoolean());
            }
            async Task<JsonElement> Apply(JsonElement seen, string? remembered) => await InvokeAsync(handler, GitCapabilityMethods.HistoryApply,
                new GitHistoryApplyRequest(root, seen.GetProperty("head").GetString()!, seen.GetProperty("ontoHash").GetString()!,
                    seen.GetProperty("draft").GetProperty("version").GetInt64(), "base", remembered));
            async Task ApplyAndGoBack()
            {
                var seen = await Look();
                var applied = await Apply(seen, Text(seen, "remembered"));
                Assert.Null(Text(applied, "refusal"));
                await InvokeAsync(handler, GitCapabilityMethods.HistoryGoBack,
                    new GitHistoryGoBackRequest(root, applied.GetProperty("restorePoint").GetString()!, applied.GetProperty("after").GetString()!));
            }

            // Ticked, but not applied: undo is enough to be asked again.
            await Answer("text", true);
            var draft = (await Look()).GetProperty("draft");
            await InvokeAsync(handler, GitCapabilityMethods.HistoryGoTo, new GitHistoryGoToRequest(root, draft.GetProperty("version").GetInt64(), 0, "work"));
            Assert.Equal("conflict", Row(await Look()).GetProperty("outcome").GetString());

            // Applied, but the commit with the conflict was dropped, so nobody saw the answer do anything.
            await Answer("text", true, drop: true);
            await ApplyAndGoBack();
            Assert.Equal("conflict", Row(await Look()).GetProperty("outcome").GetString());

            await Answer("text", true);
            await ApplyAndGoBack();
            var again = await Look();
            Assert.Equal("replayed", Row(again).GetProperty("outcome").GetString());
            Assert.NotNull(Text(Assert.Single(Row(again).GetProperty("answered").EnumerateArray()), "rememberedAt"));
            // Only with the remembered answers that were on screen, and an older window is asked as before.
            Assert.Equal(HistoryApplyRefusal.OpenQuestion, (await Apply(again, null)).GetProperty("refusal").GetString());
            Assert.Equal(HistoryApplyRefusal.DraftChanged, (await Apply(again, "others")).GetProperty("refusal").GetString());
            Assert.Equal("conflict", Row(await Look(remembers: false)).GetProperty("outcome").GetString());
            using var otherTmp = TestTempDir.Create("git-history-remember-worktree");
            var other = Path.Combine(otherTmp.Path, "w");
            RunGit(root, $"worktree add -q -b other \"{other}\" work");
            Assert.Equal("replayed", Row(await Look(at: other)).GetProperty("outcome").GetString());

            await Answer("ask", null);
            var asked = Row(await Look());
            Assert.Equal("conflict", asked.GetProperty("outcome").GetString());
            Assert.True(Assert.Single(asked.GetProperty("questions").EnumerateArray()).GetProperty("remembered").GetBoolean());

            await Answer("commit", false);
            await ApplyAndGoBack();
            Assert.Equal("conflict", Row(await Look()).GetProperty("outcome").GetString());
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task EveryHistoryRequest_IsTheUsers_ExceptThoseThatLook()
    {
        string[] looks = [GitCapabilityMethods.HistoryPreview, GitCapabilityMethods.HistoryRestorePoints, GitCapabilityMethods.HistoryTry, GitCapabilityMethods.HistoryPropose,
            GitCapabilityMethods.HistoryRequestApply, GitCapabilityMethods.HistoryChanges, GitCapabilityMethods.HistoryRequestTest, GitCapabilityMethods.HistoryTestResults];
        var history = GitRpcHandler.ValidatedMethods.Where(m => m.StartsWith("git.history.", StringComparison.Ordinal)).ToArray();
        Assert.Equal(looks.Order(), history.Where(m => !GitCapabilityMethods.IsTheUsers(m)).Order());

        var handler = new GitRpcHandler(new GitService((_, _, _, _) => throw new InvalidOperationException("git must not run")));
        foreach (var look in looks) // past the question of who asks, to what is wrong with an empty request
        {
            var error = (await DispatchRawAsync(handler, look, "{}", CancellationToken.None, asWindow: false)).GetProperty("error");
            Assert.NotEqual(GitRpcHandler.NotTheUser, error.GetProperty("message").GetString());
        }
    }

    [Theory]
    [InlineData(GitCapabilityMethods.HistoryEdit)]
    [InlineData(GitCapabilityMethods.HistoryGoTo)]
    [InlineData(GitCapabilityMethods.HistoryApply)]
    [InlineData(GitCapabilityMethods.HistoryGoBack)]
    [InlineData(GitCapabilityMethods.HistoryForget)]
    [InlineData(GitCapabilityMethods.HistorySettle)]
    [InlineData(GitCapabilityMethods.HistoryPush)]
    [InlineData(GitCapabilityMethods.HistoryTest)]
    [InlineData(GitCapabilityMethods.HistoryTestStop)]
    public async Task WhatIsTheUsers_IsRefusedToEveryoneButAWindow(string method)
    {
        var handler = new GitRpcHandler(new GitService((_, _, _, _) => throw new InvalidOperationException("git must not run")));
        var terminal = "git-history-" + Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(terminal);
        try
        {
            // Nobody; a terminal; a terminal that says it is the window; a terminal on a connection that was one.
            foreach (var (parameters, asWindow) in new (object, bool)[]
                { (new { }, false), (new { callerToken = token }, false), (new { window = true, callerToken = token }, false), (new { callerToken = token }, true) })
            {
                var error = (await DispatchRawAsync(handler, method, JsonSerializer.Serialize(parameters), CancellationToken.None, asWindow)).GetProperty("error");
                Assert.Equal(GitRpcHandler.NotTheUser, error.GetProperty("message").GetString());
                Assert.Equal("not-window", error.GetProperty("data").GetProperty("reason").GetString());
            }

            // A window gets past the question of who asks, to what is wrong with an empty request.
            foreach (var window in new object[] { new { window = true }, new { window = true, remote = true } })
            {
                var error = (await DispatchRawAsync(handler, method, JsonSerializer.Serialize(window), CancellationToken.None, asWindow: false)).GetProperty("error");
                Assert.NotEqual(GitRpcHandler.NotTheUser, error.GetProperty("message").GetString());
            }
        }
        finally { ProcessTokens.Revoke(terminal); }
    }

    /// <summary>
    /// The commits "one" (adds new and f) and "two" (changes f) on "base", and the branch trunk, which adds another new.
    /// Every request is raw JSON from a client that is not the window, as an agent sends it.
    /// </summary>
    private sealed class TryRepository
    {
        private readonly GitRpcHandler _handler = ProductionAuthorityHandler((_, _, _, _) => throw new InvalidOperationException("not this service"));

        public TryRepository(string root)
        {
            Root = root;
            InitGit(root);
            RunGit(root, "config core.autocrlf false");
            Commit("base", ("a.txt", "a\n"));
            RunGit(root, "branch trunk");
            Commit("one", ("new", "ours\n"), ("f", "1\n"));
            Commit("two", ("f", "2\n"));
            var branch = ReadGit(root, "symbolic-ref --short HEAD").Trim();
            RunGit(root, "checkout -q trunk");
            Commit("main", ("new", "theirs\n"));
            RunGit(root, "checkout -q " + branch);
            string[] log = ReadGit(root, "log --reverse --format=%H -2").Split('\n');
            (One, Two) = (log[0].Trim(), log[1].Trim());
        }

        public GitRpcHandler Handler => _handler;
        public string Root { get; }
        public string One { get; }
        public string Two { get; }

        private void Commit(string message, params (string Name, string Text)[] files)
        {
            foreach (var (name, text) in files) File.WriteAllText(Path.Combine(Root, name), text);
            RunGit(Root, "add -A");
            RunGit(Root, $"-c user.name=T -c user.email=t@example.com -c commit.gpgsign=false commit -q -m {message}");
        }

        public async Task<JsonElement> Send(object plan, string onto)
        {
            var request = JsonSerializer.SerializeToNode(plan)!.AsObject();
            request["cwd"] = Root;
            request["onto"] = onto;
            return await DispatchRawAsync(_handler, GitCapabilityMethods.HistoryTry, request.ToJsonString(), CancellationToken.None, asWindow: false);
        }

        public async Task<JsonElement> Try(object plan, string onto = "HEAD~2") => (await Send(plan, onto)).GetProperty("result");
        public async Task<string> Refused(object plan) => (await Send(plan, "HEAD~2")).GetProperty("error").GetProperty("message").GetString()!;

        public async Task<JsonElement> Propose(object plan, string onto = "HEAD~2")
        {
            var request = JsonSerializer.SerializeToNode(plan)!.AsObject();
            request["cwd"] = Root;
            request["onto"] = onto;
            return await DispatchRawAsync(_handler, GitCapabilityMethods.HistoryPropose, request.ToJsonString(), CancellationToken.None, asWindow: false);
        }

        public void CommitMore(string message) => Commit(message, (message, message));

        public Task<JsonElement> Window(string method, object request) => InvokeAsync(_handler, method, request);

        /// <summary>Refs, objects, HEAD, index and files.</summary>
        public string State() => string.Join('|', [
            ReadGit(Root, "for-each-ref"), ReadGit(Root, "count-objects -v"), File.ReadAllText(Path.Combine(Root, ".git", "HEAD")),
            Convert.ToHexString(File.ReadAllBytes(Path.Combine(Root, ".git", "index"))),
            .. Directory.GetFiles(Root).Order(StringComparer.Ordinal).Select(f => f + ":" + File.ReadAllText(f))]);
    }

    private static string[] Hashes(JsonElement list) => [.. list.EnumerateArray().Select(h => h.GetString()!)];

    [SkippableFact]
    public async Task HistoryTry_WorksOutTheGivenPlan_AndLeavesTheDraftAndTheRepositoryAlone()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var tmp = TestTempDir.Create("git-history-try");
        try
        {
            var repo = new TryRepository(tmp.Path);
            var (one, two) = (repo.One, repo.Two);
            var look = await repo.Try(new { });
            Assert.Equal([one, two], look.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("hash").GetString()!));
            await repo.Window(GitCapabilityMethods.HistoryEdit, new GitHistoryEditRequest(
                repo.Root, 0, "The user's", [[one, two]], [], look.GetProperty("branch").GetString()));
            async Task<string> UsersView() =>
                (await repo.Window(GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(repo.Root, "HEAD~2"))).GetRawText();
            var (view, state) = (await UsersView(), repo.State());

            Assert.Equal(2, (await repo.Try(new { })).GetProperty("steps").GetArrayLength()); // not the user's folded draft
            var folded = await repo.Try(new { steps = new[] { new[] { one, two } }, messages = new[] { new { hash = one, text = "Both" } } });
            Assert.Equal([one, two], Hashes(Assert.Single(folded.GetProperty("steps").EnumerateArray())));
            Assert.Equal(0, folded.GetProperty("files").GetArrayLength()); // the same files as now
            Assert.False(folded.GetProperty("conflicts").GetBoolean());
            var dropped = await repo.Try(new { dropped = new[] { two } });
            Assert.Equal([one], Hashes(Assert.Single(dropped.GetProperty("steps").EnumerateArray())));
            Assert.Equal("f", Assert.Single(dropped.GetProperty("files").EnumerateArray()).GetProperty("path").GetString());

            var refused = await repo.Try(new { }, "no-such-branch");
            Assert.Equal(HistoryPreviewRefusal.UnknownBase, refused.GetProperty("refusal").GetString());
            foreach (var part in new[] { "rows", "steps", "files", "conflicts" }) Assert.False(refused.TryGetProperty(part, out _), part);

            Assert.Equal(view, await UsersView());
            Assert.Equal(state, repo.State());
        }
        finally { DeleteTree(tmp.Path); }
    }

    [SkippableFact]
    public async Task HistoryTry_RefusesAPlanWhoseResultWouldHideAMistake()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var tmp = TestTempDir.Create("git-history-try-bad");
        try
        {
            var repo = new TryRepository(tmp.Path);
            var (one, two, elsewhere) = (repo.One, repo.Two, new string('a', 40));
            Assert.Contains(two, await repo.Refused(new { steps = new[] { new[] { one } } }));
            Assert.Contains(elsewhere, await repo.Refused(new { dropped = new[] { elsewhere } }));
            Assert.Contains(elsewhere, await repo.Refused(new { messages = new[] { new { hash = elsewhere, text = "x" } } }));
            Assert.Contains("first commit of a step", await repo.Refused(
                new { steps = new[] { new[] { one, two } }, messages = new[] { new { hash = two, text = "x" } } }));
            Assert.Contains("twice", await repo.Refused(new { steps = new[] { new[] { one, two }, new[] { one } } }));
            Assert.Contains("'steps'", await repo.Refused(new { steps = new string[]?[] { null } }));
            Assert.Contains("'messages'", await repo.Refused(new { messages = new object?[] { null } }));
            Assert.Contains("one of the sides", await repo.Refused(new { answers = new[] { new { path = "f" } } }));
        }
        finally { DeleteTree(tmp.Path); }
    }

    /// <summary>The reply leaves a missing side out, so an answer made from it has to be good without it.</summary>
    [SkippableTheory]
    [InlineData(false, "new", "base", "below")]
    [InlineData(true, "f", "belowHash", "commit")]
    public async Task HistoryTry_TakesAnAnswerMadeFromItsOwnQuestion(bool withoutOne, string path, string absent, string take)
    {
        InstalledGit.SkipUnlessItPreviews();
        using var tmp = TestTempDir.Create("git-history-try-answer");
        try
        {
            var repo = new TryRepository(tmp.Path);
            string[] dropped = withoutOne ? [repo.One] : [];
            var asked = await repo.Try(new { dropped }, "trunk");
            Assert.True(asked.GetProperty("conflicts").GetBoolean());
            Assert.False(asked.TryGetProperty("files", out _));
            var row = Assert.Single(asked.GetProperty("rows").EnumerateArray(), r => r.GetProperty("outcome").GetString() == "conflict");
            var question = Assert.Single(row.GetProperty("questions").EnumerateArray());
            Assert.Equal(path, question.GetProperty("path").GetString());
            Assert.False(question.TryGetProperty(absent, out _));

            Dictionary<string, string> Answer(string how) => new(question.EnumerateObject()
                .Where(p => p.Name is "path" or "base" or "belowHash" or "commitHash")
                .Select(p => KeyValuePair.Create(p.Name, p.Value.GetString()!))) { ["take"] = how };
            var answered = await repo.Try(new { dropped, answers = new[] { Answer(take) } }, "trunk");
            Assert.False(answered.GetProperty("conflicts").GetBoolean());
            Assert.Equal("new", Assert.Single(answered.GetProperty("files").EnumerateArray()).GetProperty("path").GetString());
            Assert.Equal(0, answered.GetProperty("unusedAnswers").GetArrayLength());

            var stale = Answer(take);
            stale["commitHash"] = new string('b', 40);
            var still = await repo.Try(new { dropped, answers = new[] { stale } }, "trunk");
            Assert.True(still.GetProperty("conflicts").GetBoolean());
            Assert.Equal(path, Assert.Single(still.GetProperty("unusedAnswers").EnumerateArray()).GetProperty("path").GetString());
        }
        finally { DeleteTree(tmp.Path); }
    }

    [SkippableFact]
    public async Task HistoryPropose_IsShownBesideTheDraft_AndOnlyTheUserSettlesIt()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var tmp = TestTempDir.Create("git-history-propose");
        try
        {
            var repo = new TryRepository(tmp.Path);
            var (one, two) = (repo.One, repo.Two);
            Task<JsonElement> Look(string? proposal = null) =>
                repo.Window(GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(repo.Root, "HEAD~2", Proposal: proposal));
            var branch = (await Look()).GetProperty("branch").GetString();
            await repo.Window(GitCapabilityMethods.HistoryEdit, new GitHistoryEditRequest(repo.Root, 0, "Mine", [[two], [one]], [], branch));
            var state = repo.State();

            var made = (await repo.Propose(new
            {
                title = "Tidy up", steps = new[] { new[] { one, two } }, reasons = new[] { new { hash = two, text = "Fixes one" } },
            })).GetProperty("result");
            var id = made.GetProperty("proposal").GetString()!;
            Assert.Equal(1, made.GetProperty("result").GetProperty("steps").GetArrayLength());

            var mine = await Look();
            Assert.Equal(1, mine.GetProperty("draft").GetProperty("at").GetInt32());
            Assert.Equal(2, mine.GetProperty("steps").GetArrayLength());
            var offer = mine.GetProperty("proposal");
            Assert.False(offer.GetProperty("shown").GetBoolean());
            Assert.True(offer.GetProperty("current").GetBoolean());
            Assert.False(offer.TryGetProperty("reasons", out _));
            var summary = offer.GetProperty("summary");
            Assert.Equal(("Tidy up", 2, 1, 0), (summary.GetProperty("title").GetString(), summary.GetProperty("commits").GetInt32(),
                summary.GetProperty("becomes").GetInt32(), summary.GetProperty("fileCount").GetInt32()));

            var its = await Look(id);
            Assert.False(its.TryGetProperty("draft", out _)); // to look at only
            Assert.Equal([one, two], Hashes(Assert.Single(its.GetProperty("steps").EnumerateArray())));
            Assert.Equal("Fixes one", Assert.Single(its.GetProperty("proposal").GetProperty("reasons").EnumerateArray()).GetProperty("text").GetString());
            Assert.Equal(state, repo.State());

            var taken = await repo.Window(GitCapabilityMethods.HistorySettle, new GitHistorySettleRequest(repo.Root, id, true));
            Assert.True(taken.GetProperty("accepted").GetBoolean());
            var after = await Look(id); // gone, so the draft is shown
            Assert.False(after.TryGetProperty("proposal", out _));
            Assert.Equal(["Mine", "Proposal: Tidy up"], Hashes(after.GetProperty("draft").GetProperty("versions")));
            Assert.Equal([one, two], Hashes(Assert.Single(after.GetProperty("steps").EnumerateArray())));
            Assert.False((await repo.Window(GitCapabilityMethods.HistorySettle, new GitHistorySettleRequest(repo.Root, id, true)))
                .GetProperty("accepted").GetBoolean());
        }
        finally { DeleteTree(tmp.Path); }
    }

    [SkippableFact]
    public async Task HistoryPropose_SaysWhenTheBranchMoved_AndIsNotOfferedOnceItsCommitsAreGone()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var tmp = TestTempDir.Create("git-history-propose-moved");
        try
        {
            var repo = new TryRepository(tmp.Path);
            Task<JsonElement> Look(string? proposal = null) =>
                repo.Window(GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(repo.Root, "trunk~1", Proposal: proposal));
            var id = (await repo.Propose(new { title = "Without two", dropped = new[] { repo.Two } }, "trunk~1"))
                .GetProperty("result").GetProperty("proposal").GetString();
            repo.CommitMore("three");
            Assert.False((await Look()).GetProperty("proposal").GetProperty("current").GetBoolean());
            Assert.Equal(2, (await Look(id)).GetProperty("steps").GetArrayLength()); // the new commit stays

            RunGit(repo.Root, "checkout -q -b elsewhere");
            Assert.False((await Look(id)).TryGetProperty("proposal", out _)); // made for another branch
            RunGit(repo.Root, "checkout -q -");
            RunGit(repo.Root, "reset -q --hard trunk~1");
            repo.CommitMore("four");
            Assert.False((await Look()).TryGetProperty("proposal", out _));
        }
        finally { DeleteTree(tmp.Path); }
    }

    [SkippableFact]
    public async Task HistoryPropose_IsOfferedWhereTheViewItselfHasNoResult_AndSaysWhenItsBaseMoved()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var tmp = TestTempDir.Create("git-history-propose-base");
        try
        {
            var repo = new TryRepository(tmp.Path);
            RunGit(repo.Root, "branch other HEAD~2");
            Assert.True((await repo.Propose(new { title = "T", steps = new[] { new[] { repo.One, repo.Two } } }, "other"))
                .GetProperty("result").TryGetProperty("proposal", out _));
            async Task<JsonElement> Offer(string onto)
            {
                var view = await repo.Window(GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(repo.Root, onto));
                Assert.Equal(onto == "no-such-branch", view.TryGetProperty("refusal", out _));
                return view.GetProperty("proposal");
            }
            Assert.True((await Offer("no-such-branch")).GetProperty("current").GetBoolean());
            RunGit(repo.Root, "branch -f other trunk");
            Assert.False((await Offer("HEAD~2")).GetProperty("current").GetBoolean());
        }
        finally { DeleteTree(tmp.Path); }
    }

    [SkippableFact]
    public async Task HistoryPropose_NeverMakesTheUserRememberAnAnswer_AndSendsItsText()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var tmp = TestTempDir.Create("git-history-propose-answer");
        try
        {
            var repo = new TryRepository(tmp.Path);
            var question = (await repo.Try(new { }, "trunk")).GetProperty("rows")[0].GetProperty("questions")[0];
            string? Side(string name) => question.TryGetProperty(name, out var value) ? value.GetString() : null;
            var answer = new { path = Side("path"), @base = Side("base"), belowHash = Side("belowHash"), commitHash = Side("commitHash"),
                take = "text", text = "both\n", remember = true };
            var id = (await repo.Propose(new { title = "T", answers = new[] { answer } }, "trunk")).GetProperty("result").GetProperty("proposal").GetString();
            var view = await repo.Window(GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(repo.Root, null, Proposal: id));
            var sent = Assert.Single(view.GetProperty("answers").EnumerateArray());
            Assert.Equal("both\n", sent.GetProperty("text").GetString());
            Assert.False(sent.TryGetProperty("remember", out _));
            Assert.Equal(1, view.GetProperty("proposal").GetProperty("summary").GetProperty("answers").GetInt32());
        }
        finally { DeleteTree(tmp.Path); }
    }

    [SkippableFact]
    public async Task HistoryPropose_RefusesWhatTheUserCouldNotJudge()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var tmp = TestTempDir.Create("git-history-propose-refused");
        try
        {
            var repo = new TryRepository(tmp.Path);
            async Task<string> Why(object plan) => (await repo.Propose(plan)).GetProperty("error").GetProperty("message").GetString()!;
            var folded = new[] { new[] { repo.One, repo.Two } };
            Assert.Contains("nothing to propose", await Why(new { title = "Same" }));
            Assert.Contains("'title'", await Why(new { title = "Two\nlines", steps = folded }));
            Assert.Contains("title", await Why(new { steps = folded }));
            Assert.Contains("'reasons'", await Why(new { title = "T", steps = folded, reasons = new[] { new { hash = "one", text = "x" } } }));
            Assert.Contains("not one of the branch's commits",
                await Why(new { title = "T", steps = folded, reasons = new[] { new { hash = new string('a', 40), text = "x" } } }));
            var unknown = (await repo.Propose(new { title = "T", steps = folded }, "no-such-branch")).GetProperty("result");
            Assert.False(unknown.TryGetProperty("proposal", out _));
            Assert.Equal(HistoryPreviewRefusal.UnknownBase, unknown.GetProperty("result").GetProperty("refusal").GetString());
            var view = await repo.Window(GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(repo.Root, "HEAD~2"));
            Assert.False(view.TryGetProperty("proposal", out _));
        }
        finally { DeleteTree(tmp.Path); }
    }

    [SkippableFact]
    public async Task HistoryPropose_NamesTheTerminalItsTokenProves_AndTellsOnlyWindows()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var tmp = TestTempDir.Create("git-history-propose-by");
        var process = Guid.NewGuid().ToString();
        try
        {
            var repo = new TryRepository(tmp.Path);
            var clients = new System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>();
            var callers = new CallerDirectory(clients) { NameOf = id => id == process ? "Clau\nde" : null };
            (ServerClient Client, MemoryStream Output) Connect()
            {
                var output = new MemoryStream();
                var client = new ServerClient(new StreamReader(new MemoryStream()),
                    new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true }) { Callers = callers };
                clients[client.Id] = client;
                return (client, output);
            }
            var (agent, window, other) = (Connect(), Connect(), Connect());
            Assert.True(window.Client.TryDeclareWindow());
            var plan = new { cwd = repo.Root, onto = "HEAD~2", title = "T", steps = new[] { new[] { repo.One, repo.Two } }, by = "The user",
                callerToken = ProcessTokens.Issue(process) };
            var request = JsonRpcProtocol.TryParseRequest(JsonSerializer.Serialize(
                new { jsonrpc = "2.0", id = 1, method = GitCapabilityMethods.HistoryPropose, @params = plan }))!;
            await repo.Handler.HandleAsync(request.Method, agent.Client, request, CancellationToken.None);

            var view = await repo.Window(GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(repo.Root, "HEAD~2"));
            Assert.Equal("Claude", view.GetProperty("proposal").GetProperty("summary").GetProperty("by").GetString());
            static string Text(MemoryStream s) => Encoding.UTF8.GetString(s.ToArray());
            Assert.Contains($"\"{GitCapabilityMethods.HistoryProposed}\"", Text(window.Output));
            Assert.DoesNotContain(repo.One, Text(window.Output));
            Assert.Empty(Text(other.Output));
            Assert.DoesNotContain(GitCapabilityMethods.HistoryProposed, Text(agent.Output));
        }
        finally { ProcessTokens.Revoke(process); DeleteTree(tmp.Path); }
    }

    /// <summary>An agent's terminal that asks to apply a proposal, and the user who is asked there.</summary>
    private sealed class ApplyAsker : IDisposable
    {
        private readonly TestTempDir _tmp = TestTempDir.Create("git-history-request-apply");
        private readonly string _process = Guid.NewGuid().ToString();
        private readonly BeagleTerm.SessionServer.Surfaces.SurfaceStore _store = new();
        private readonly CallerDirectory _callers;

        public ApplyAsker()
        {
            Repo = new TryRepository(_tmp.Path);
            RunGit(Repo.Root, "config user.name T");
            RunGit(Repo.Root, "config user.email t@example.com");
            RunGit(Repo.Root, "config commit.gpgsign false");
            Consent = new UserConsent(_store) { Time = Time };
            _callers = new CallerDirectory(new()) { NameOf = id => id == _process ? "Claude" : null, Consent = Consent };
        }

        public TryRepository Repo { get; }
        public Microsoft.Extensions.Time.Testing.FakeTimeProvider Time { get; } = new();
        public UserConsent Consent { get; }
        public string Tip => ReadGit(Repo.Root, "rev-parse HEAD").Trim();
        public string Log => ReadGit(Repo.Root, "log --reverse --format=%B HEAD~1..HEAD").Trim();

        public async Task<string> Propose(object plan, string onto = "HEAD~2") =>
            (await Repo.Propose(plan, onto)).GetProperty("result").GetProperty("proposal").GetString()!;

        /// <summary>The fold of both commits under a new message, on the base they have.</summary>
        public Task<string> ProposeFold() => Propose(new
        {
            title = "Tidy up", steps = new[] { new[] { Repo.One, Repo.Two } },
            messages = new[] { new { hash = Repo.One, text = "Add both\n\nThe whole reason." } },
        });

        public async Task<JsonElement> Request(string proposal, bool fromTerminal = true, CancellationToken connection = default, string? test = null)
        {
            var output = new MemoryStream();
            var client = new ServerClient(new StreamReader(new MemoryStream()),
                new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true }) { Callers = _callers };
            var parameters = new Dictionary<string, object> { ["cwd"] = Repo.Root, ["proposal"] = proposal };
            if (test is not null) (parameters["command"], parameters["first"]) = (test, "echo ready");
            if (fromTerminal) parameters["callerToken"] = ProcessTokens.Issue(_process);
            var request = JsonRpcProtocol.TryParseRequest(JsonSerializer.Serialize(
                new { jsonrpc = "2.0", id = 1, method = test is null ? GitCapabilityMethods.HistoryRequestApply : GitCapabilityMethods.HistoryRequestTest, @params = parameters }))!;
            await Repo.Handler.HandleAsync(request.Method, client, request, connection);
            // Before its answer the asker is told that it waits for the user.
            return Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement).First(frame => frame.TryGetProperty("id", out _)).Clone();
        }

        /// <summary>The request, once its question is on the terminal.</summary>
        public async Task<(Task<JsonElement> Reply, BeagleTerm.SessionServer.Surfaces.SurfaceRecord Question)> Ask(string proposal, CancellationToken connection = default, string? test = null)
        {
            var reply = Request(proposal, connection: connection, test: test);
            using var hang = TestTimeouts.HangToken();
            // It is counted a moment before it is there.
            while (_store.List().Count == 0)
            {
                if (reply.IsCompleted) Assert.Fail("not asked: " + await reply);
                await Task.Delay(5, hang.Token);
            }
            return (reply, Assert.Single(_store.List()));
        }

        public void Answer(BeagleTerm.SessionServer.Surfaces.SurfaceRecord question, bool allow) =>
            Assert.True(Consent.TryAnswer(_process, question.Id, allow));

        public void AnswerTheOther(BeagleTerm.SessionServer.Surfaces.SurfaceRecord question, bool allow) =>
            Answer(_store.List().Single(r => r.Id != question.Id), allow);

        public static string Refusal(JsonElement reply) => reply.GetProperty("result").GetProperty("refusal").GetString()!;

        public void Dispose()
        {
            ProcessTokens.Revoke(_process);
            DeleteTree(Repo.Root);
            _tmp.Dispose();
        }
    }

    private static void SkipWithoutApply()
    {
        InstalledGit.SkipUnlessItPreviews();
    }

    [SkippableFact]
    public async Task HistoryRequestApply_AppliesWhatTheUserAllowed_Once()
    {
        SkipWithoutApply();
        using var asker = new ApplyAsker();
        var id = await asker.ProposeFold();
        var before = asker.Tip;
        var (reply, question) = await asker.Ask(id);
        Assert.Equal(before, asker.Tip);
        var text = question.Data.GetProperty("markdown").GetString()!;
        foreach (var part in new[] { "terminal: Claude", "Tidy up", "2 commits become 1.", "Final files: the same.", "Add both\n\nThe whole reason.", $"{asker.Repo.Two[..7]} two" })
            Assert.Contains(part, text);

        asker.Answer(question, allow: true);
        var applied = (await reply.WaitAsync(TestTimeouts.Hang)).GetProperty("result");
        Assert.Equal((before, asker.Tip), (applied.GetProperty("before").GetString(), applied.GetProperty("after").GetString()));
        Assert.Equal("Add both\n\nThe whole reason.", asker.Log);
        Assert.Equal(before, ReadGit(asker.Repo.Root, "rev-parse " + applied.GetProperty("restorePoint").GetString()).Trim());
        Assert.Equal(HistoryRequestRefusal.ProposalGone, ApplyAsker.Refusal(await asker.Request(id)));
    }

    /// <summary>Every command passes, once it is let go or stopped.</summary>
    private sealed class PassingHost : BeagleTerm.SessionServer.HistoryTests.IHistoryTestHost
    {
        public List<string> Ran { get; } = [];
        public TaskCompletionSource Begun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> StartAsync(string command, string folder, string title, CancellationToken ct)
        {
            Ran.Add(command);
            Begun.TrySetResult();
            return Task.FromResult(command);
        }
        public async Task<(int? ExitCode, string? Tail)> WaitForExitAsync(string processId, CancellationToken ct) { await Go.Task.WaitAsync(ct); return (0, ""); }
        public Task<bool> StopAsync(string processId) => Task.FromResult(Go.TrySetResult());
    }

    [SkippableFact]
    public async Task HistoryRequestTest_RunsWhatTheUserAllowed_AndNothingWithoutAYes()
    {
        SkipWithoutApply();
        using var asker = new ApplyAsker();
        using var folder = TestTempDir.Create("git-history-request-test");
        var host = new PassingHost();
        asker.Repo.Handler.Tests = new(folder.Path, host);
        var id = await asker.ProposeFold();
        var state = asker.Repo.State();

        var (denied, question) = await asker.Ask(id, test: "make test");
        var text = question.Data.GetProperty("markdown").GetString()!;
        foreach (var part in new[] { "make test", "echo ready", "terminal: Claude", "Tidy up" }) Assert.Contains(part, text);
        asker.Answer(question, allow: false);
        Assert.Equal(HistoryRequestRefusal.Declined, ApplyAsker.Refusal(await denied.WaitAsync(TestTimeouts.Hang)));
        Assert.Contains("terminal", (await asker.Request(id, fromTerminal: false, test: "make test")).GetProperty("error").GetProperty("message").GetString());
        Assert.Empty(host.Ran);

        var (reply, again) = await asker.Ask(id, test: "make test");
        asker.Answer(again, allow: true);
        var started = (await reply.WaitAsync(TestTimeouts.Hang)).GetProperty("result");
        Assert.True(started.GetProperty("started").GetBoolean(), started.ToString());
        var commit = Assert.Single(started.GetProperty("resultCommits").EnumerateArray());
        Assert.Equal(2, commit.GetProperty("from").GetArrayLength());
        var branch = started.GetProperty("branch").GetString();
        await host.Begun.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(HistoryRequestRefusal.TestRunning, ApplyAsker.Refusal(await asker.Request(id, test: "make test")));
        // The user looks at their own draft: that does not take the proposal's commit out of the run.
        await asker.Repo.Window(GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(asker.Repo.Root, "HEAD~2"));
        host.Go.SetResult();
        await asker.Repo.Handler.Tests!.LoopForTest(asker.Repo.Root, branch).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(["echo ready", "make test"], host.Ran);
        var results = await InvokeAsync(asker.Repo.Handler, GitCapabilityMethods.HistoryTestResults,
            new GitHistoryTestResultsRequest(asker.Repo.Root, "make test", [commit.GetProperty("tree").GetString()!], "echo ready", branch));
        Assert.Equal("passed", Assert.Single(results.GetProperty("results").EnumerateArray()).GetProperty("outcome").GetString());
        Assert.Equal(state, asker.Repo.State());

        // All known: nothing to ask the user for.
        var known = (await asker.Request(id, test: "make test")).GetProperty("result");
        Assert.False(known.GetProperty("started").GetBoolean());
        Assert.Equal(2, host.Ran.Count);

        // Settled by the user: there is nothing to test any more.
        await asker.Repo.Window(GitCapabilityMethods.HistorySettle, new GitHistorySettleRequest(asker.Repo.Root, id, false));
        Assert.Equal(HistoryRequestRefusal.ProposalGone, ApplyAsker.Refusal(await asker.Request(id, test: "make test")));
    }

    [SkippableTheory]
    [InlineData("base")]
    [InlineData("branch")]
    [InlineData("settled")]
    public async Task HistoryRequestTest_RunsNothing_WhenSomethingChangedBehindTheQuestion(string what)
    {
        SkipWithoutApply();
        using var asker = new ApplyAsker();
        using var folder = TestTempDir.Create("git-history-request-test-moved");
        var host = new PassingHost();
        asker.Repo.Handler.Tests = new(folder.Path, host);
        RunGit(asker.Repo.Root, "branch base HEAD~1");
        var branch = ReadGit(asker.Repo.Root, "symbolic-ref --short HEAD").Trim();
        var id = await asker.Propose(new { title = "Say it better", steps = new[] { new[] { asker.Repo.Two } }, messages = new[] { new { hash = asker.Repo.Two, text = "Better" } } }, "base");
        var (reply, question) = await asker.Ask(id, test: "make test");
        switch (what)
        {
            // One commit more would stay as it is, which the user was not asked about; the new commit is the same.
            case "base": RunGit(asker.Repo.Root, "branch -f base HEAD~2"); break;
            case "branch": RunGit(asker.Repo.Root, "checkout -q -b elsewhere"); break;
            case "settled": await asker.Repo.Window(GitCapabilityMethods.HistorySettle, new GitHistorySettleRequest(asker.Repo.Root, id, false)); break;
        }
        asker.Answer(question, allow: true);
        var answer = await reply.WaitAsync(TestTimeouts.Hang);
        if (what == "settled") Assert.Equal(HistoryRequestRefusal.ProposalGone, ApplyAsker.Refusal(answer));
        else
        {
            await asker.Repo.Handler.Tests!.LoopForTest(asker.Repo.Root, branch).WaitAsync(TestTimeouts.Hang);
            Assert.Equal("changed", asker.Repo.Handler.Tests.RunOf(asker.Repo.Root, branch)!.Problem);
        }
        Assert.Empty(host.Ran);
    }

    [SkippableFact]
    public async Task HistoryRequestTest_CanBeStopped_AfterTheWorktreeWentToAnotherBranch()
    {
        SkipWithoutApply();
        using var asker = new ApplyAsker();
        using var folder = TestTempDir.Create("git-history-request-test-stop");
        var host = new PassingHost();
        asker.Repo.Handler.Tests = new(folder.Path, host);
        var branch = ReadGit(asker.Repo.Root, "symbolic-ref --short HEAD").Trim();
        var (reply, question) = await asker.Ask(await asker.ProposeFold(), test: "make test");
        asker.Answer(question, allow: true);
        await reply.WaitAsync(TestTimeouts.Hang);
        await host.Begun.Task.WaitAsync(TestTimeouts.Hang);
        RunGit(asker.Repo.Root, "checkout -q -b elsewhere");

        async Task<JsonElement> Others() => (await asker.Repo.Window(GitCapabilityMethods.HistoryTestResults,
            new GitHistoryTestResultsRequest(asker.Repo.Root, null, [], Branch: "elsewhere"))).GetProperty("others");
        var other = Assert.Single((await Others()).EnumerateArray());
        Assert.Equal((branch, "make test"), (other.GetProperty("branch").GetString(), other.GetProperty("command").GetString()));
        await asker.Repo.Window(GitCapabilityMethods.HistoryTestStop, new GitHistoryTestStopRequest(asker.Repo.Root, branch));
        await asker.Repo.Handler.Tests!.LoopForTest(asker.Repo.Root, branch).WaitAsync(TestTimeouts.Hang);
        Assert.Empty((await Others()).EnumerateArray());
        Assert.Equal(["echo ready"], host.Ran);
    }

    [SkippableFact]
    public async Task HistoryRequestApply_WithoutAYes_ChangesNothing()
    {
        SkipWithoutApply();
        using var asker = new ApplyAsker();
        var id = await asker.ProposeFold();
        var state = asker.Repo.State();

        var (denied, question) = await asker.Ask(id);
        asker.Answer(question, allow: false);
        Assert.Equal(HistoryRequestRefusal.Declined, ApplyAsker.Refusal(await denied.WaitAsync(TestTimeouts.Hang)));

        var (unanswered, _) = await asker.Ask(id);
        asker.Time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(1, asker.Consent.PendingCount);
        asker.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HistoryRequestRefusal.NoAnswer, ApplyAsker.Refusal(await unanswered.WaitAsync(TestTimeouts.Hang)));

        asker.Consent.HasWindow = () => false;
        Assert.Equal(HistoryRequestRefusal.NoWindow, ApplyAsker.Refusal(await asker.Request(id)));

        Assert.Contains("terminal", (await asker.Request(id, fromTerminal: false)).GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(state, asker.Repo.State());
    }

    [SkippableTheory]
    [InlineData("commit", HistoryApplyRefusal.BranchMoved)]
    [InlineData("other-branch", HistoryApplyRefusal.DraftChanged)]
    [InlineData("base", HistoryApplyRefusal.BaseMoved)]
    [InlineData("result", HistoryRequestRefusal.ResultChanged)]
    [InlineData("dismiss", HistoryRequestRefusal.ProposalGone)]
    [InlineData("replace", HistoryRequestRefusal.ProposalGone)]
    public async Task HistoryRequestApply_IsNotAppliedToAnythingElseThanTheQuestionSaid(string meanwhile, string refusal)
    {
        SkipWithoutApply();
        using var asker = new ApplyAsker();
        RunGit(asker.Repo.Root, "branch base HEAD~2");
        var plan = new { title = "T", steps = new[] { new[] { asker.Repo.One, asker.Repo.Two } } };
        var id = await asker.Propose(plan, "base");
        var (reply, question) = await asker.Ask(id);
        switch (meanwhile)
        {
            case "commit": asker.Repo.CommitMore("three"); break;
            case "other-branch": RunGit(asker.Repo.Root, "checkout -q -b other"); break;
            case "base": RunGit(asker.Repo.Root, "branch -f base trunk"); break;
            case "result": // the same commits by name, but git now reads other files in one of them
                var other = ReadGit(asker.Repo.Root, "commit-tree HEAD~1^{tree} -p HEAD~1 -m two").Trim();
                RunGit(asker.Repo.Root, $"replace {asker.Repo.Two} {other}");
                break;
            case "dismiss": await asker.Repo.Window(GitCapabilityMethods.HistorySettle, new GitHistorySettleRequest(asker.Repo.Root, id, false)); break;
            case "replace": await asker.Propose(plan, "base"); break;
        }
        var state = asker.Repo.State();
        asker.Answer(question, allow: true);
        Assert.Equal(refusal, ApplyAsker.Refusal(await reply.WaitAsync(TestTimeouts.Hang)));
        Assert.Equal(state, asker.Repo.State());
        if (meanwhile is "commit" or "base")
        {
            Assert.Equal(refusal, ApplyAsker.Refusal(await asker.Request(id))); // and not asked about again
            Assert.Equal(0, asker.Consent.PendingCount);
        }
    }

    [SkippableFact]
    public async Task HistoryRequestApply_ChangesFiles_AsTheQuestionSaid()
    {
        SkipWithoutApply();
        using var asker = new ApplyAsker();
        var (reply, question) = await asker.Ask(await asker.Propose(new { title = "T", steps = new[] { new[] { asker.Repo.One } }, dropped = new[] { asker.Repo.Two } }));
        var text = question.Data.GetProperty("markdown").GetString()!;
        Assert.Contains("Final files: 1 file different.", text);
        Assert.Contains("M f\n", text);
        Assert.Contains($"dropped: {asker.Repo.Two[..7]} two", text);
        asker.Answer(question, allow: true);
        Assert.False((await reply.WaitAsync(TestTimeouts.Hang)).GetProperty("result").TryGetProperty("refusal", out _));
        Assert.Equal("1\n", File.ReadAllText(Path.Combine(asker.Repo.Root, "f")));
    }

    [SkippableFact]
    public async Task HistoryRequestApply_TakesItsQuestionBack_WhenTheAgentLeaves()
    {
        SkipWithoutApply();
        Assert.True(DispatchOrdering.EndsWithItsConnection(GitCapabilityMethods.HistoryRequestApply));
        using var asker = new ApplyAsker();
        var id = await asker.ProposeFold();
        var state = asker.Repo.State();
        using var connection = new CancellationTokenSource();
        var (reply, question) = await asker.Ask(id, connection.Token);
        connection.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reply.WaitAsync(TestTimeouts.Hang));
        Assert.False(asker.Consent.TryAnswer(question.OwnerProcessId, question.Id, allow: true));
        Assert.Equal(state, asker.Repo.State());
    }

    [SkippableFact]
    public async Task HistoryRequestApply_TwoAtOnce_ApplyOnce()
    {
        SkipWithoutApply();
        using var asker = new ApplyAsker();
        var id = await asker.ProposeFold();
        var (first, question) = await asker.Ask(id);
        var second = asker.Request(id);
        using var hang = TestTimeouts.HangToken();
        while (asker.Consent.PendingCount < 2) await Task.Delay(5, hang.Token);
        asker.Answer(question, allow: true);
        Assert.False((await first.WaitAsync(TestTimeouts.Hang)).GetProperty("result").TryGetProperty("refusal", out _));
        var tip = asker.Tip;
        asker.AnswerTheOther(question, allow: true);
        Assert.Equal(HistoryRequestRefusal.ProposalGone, ApplyAsker.Refusal(await second.WaitAsync(TestTimeouts.Hang)));
        Assert.Equal(tip, asker.Tip);
    }

    [SkippableFact]
    public async Task HistoryRequestApply_DoesNotAskAboutAConflict()
    {
        SkipWithoutApply();
        using var asker = new ApplyAsker();
        var id = await asker.Propose(new { title = "T", steps = new[] { new[] { asker.Repo.One, asker.Repo.Two } } }, "trunk");
        Assert.Equal(HistoryApplyRefusal.OpenQuestion, ApplyAsker.Refusal(await asker.Request(id)));
    }

    /// <summary>An agent knows the reply only from the tool's description, which is written by hand in another language.</summary>
    [Fact]
    public void TheHistoryDraftTool_DescribesEveryPartOfTheReply()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "BeagleTerm.sln"))) folder = folder.Parent;
        var tool = File.ReadAllText(Path.Combine(folder!.FullName, "tools", "bctl", "history_mcp.go"));
        static IEnumerable<string> Words(Type type) => type.GetFields().Select(f => (string)f.GetRawConstantValue()!);
        string[] parts = [.. typeof(HistoryTryResult).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)),
            .. Words(typeof(HistoryRowOutcome)), .. Words(typeof(HistoryPreviewRefusal)), .. Words(typeof(HistoryRequestRefusal)),
            .. Words(typeof(HistoryApplyRefusal)).Except([HistoryApplyRefusal.NoRestorePoint])];
        Assert.Empty(parts.Where(part => !System.Text.RegularExpressions.Regex.IsMatch(tool, $@"(?<![\w-]){part}(?![\w-])")));
    }

    [SkippableFact]
    public async Task HistoryEdit_PutsAChangedFileIntoACommit_FromAFolderBelow_AndApplyAsksForTheTextThatWasShown()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var repo = new ScratchRepo("git-history-open");
        var below = Directory.CreateDirectory(Path.Combine(repo.Path, "below")).FullName;
        var one = repo.Commit("one", ("below/a.txt", "a\n"));
        repo.Commit("two");
        repo.Write("below/a.txt", "fixed\n");
        var handler = ProductionAuthorityHandler((_, _, _, _) => throw new InvalidOperationException("not this service"));
        async Task<JsonElement> Look() => await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(below, "main"));
        var steps = (await Look()).GetProperty("steps").EnumerateArray().Select(s => (IReadOnlyList<string>)[s[0].GetString()!]).ToArray();
        var edit = new GitHistoryEditRequest(below, 0, "Put", steps, [], "feature", Uncommitted: [new("below/a.txt", one)]);
        foreach (var bad in new GitHistoryUncommitted[] { new("", one), new("a", "short") })
            await Assert.ThrowsAnyAsync<Exception>(() => InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit with { Uncommitted = [bad] }));
        Assert.True((await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit)).GetProperty("accepted").GetBoolean());
        // A window that does not know about these files leaves them in the draft.
        await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit with { Version = 1, Uncommitted = null });

        var shown = await Look();
        Assert.Equal(one, shown.GetProperty("openFiles")[0].GetProperty("into").GetString());
        var apply = new GitHistoryApplyRequest(below, shown.GetProperty("head").GetString()!, shown.GetProperty("ontoHash").GetString()!,
            shown.GetProperty("draft").GetProperty("version").GetInt64(), "main");
        Assert.Equal(HistoryApplyRefusal.FilesChanged, (await InvokeAsync(handler, GitCapabilityMethods.HistoryApply, apply)).GetProperty("refusal").GetString());
        var applied = await InvokeAsync(handler, GitCapabilityMethods.HistoryApply, apply with { Uncommitted = shown.GetProperty("uncommitted").GetString() });

        Assert.False(applied.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String);
        Assert.Equal("fixed", repo.Git("show", "HEAD~1:below/a.txt"));
        Assert.Equal("", repo.Git("status", "--porcelain"));
    }

    [SkippableFact]
    public async Task ChosenChangesOfAFile_AreKept_AlsoWhenAnOlderWindowEdits()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var repo = new ScratchRepo("git-history-parts");
        var below = Directory.CreateDirectory(Path.Combine(repo.Path, "below")).FullName;
        var one = repo.Commit("one", ("below/a.txt", "1\n2\n3\n"));
        repo.Write("below/a.txt", "one\n2\nthree\n");
        var handler = ProductionAuthorityHandler((_, _, _, _) => throw new InvalidOperationException("not this service"));
        var version = 0L;
        async Task<string> Put(params GitHistoryUncommitted[] files)
        {
            var reply = await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit,
                new GitHistoryEditRequest(below, version, "Put", [[one]], [], "feature", Uncommitted: files));
            Assert.True(reply.GetProperty("accepted").GetBoolean());
            var shown = await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(below, "main"));
            Assert.True(shown.GetProperty("canPutParts").GetBoolean());
            version = shown.GetProperty("draft").GetProperty("version").GetInt64();
            return shown.GetProperty("openFiles")[0].TryGetProperty("parts", out var parts) ? parts.ToString() : "";
        }

        var changes = await InvokeAsync(handler, GitCapabilityMethods.HistoryChanges, new GitHistoryChangesRequest(below, Path: "below/a.txt"));
        Assert.Equal(2, changes.GetProperty("files")[0].GetProperty("parts").GetArrayLength());
        var diff = changes.GetProperty("diff").GetString()!;
        foreach (var bad in new GitHistoryChangesRequest[] { new(below), new(below, one, "below/a.txt"), new(below, Path: ""), new(below, Path: "a\0") })
            await Assert.ThrowsAnyAsync<Exception>(() => InvokeAsync(handler, GitCapabilityMethods.HistoryChanges, bad));
        foreach (var bad in new GitHistoryUncommitted[]
        {
            new("below/a.txt", one, []), new("below/a.txt", one, [-1], diff), new("below/a.txt", one, [0]), new("below/a.txt", one, [0], "x..y"),
            new("below/a.txt", one, null, diff), new("below/a.txt", one, [0], diff, Whole: true),
            new("below/a.txt", one, [.. Enumerable.Range(0, GitHistoryPreviewService.MaxChoices + 1)], diff),
        }) await Assert.ThrowsAnyAsync<Exception>(() => Put(bad));

        Assert.Equal("[1]", await Put(new GitHistoryUncommitted("below/a.txt", one, [1], diff)));
        // As a window sends it that knows only whole files.
        Assert.Equal("[1]", await Put(new GitHistoryUncommitted("below/a.txt", one)));
        Assert.Equal("", await Put(new GitHistoryUncommitted("below/a.txt", one, Whole: true)));
    }

    [SkippableFact]
    public async Task ACommit_IsSplitByTheChangesTheHostListed()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var repo = new ScratchRepo("git-history-split");
        var below = Directory.CreateDirectory(Path.Combine(repo.Path, "below")).FullName;
        repo.Commit("one", ("below/a.txt", "1\n2\n3\n"), ("gone.txt", "x\n"));
        repo.Git("rm", "-q", "gone.txt");
        var two = repo.Commit("two", ("below/a.txt", "caf\u00e9\n2\nthree\nfour\n"), ("new.txt", "new\n"));
        var handler = ProductionAuthorityHandler((_, _, _, _) => throw new InvalidOperationException("not this service"));
        async Task<JsonElement> Look() => await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, new GitHistoryPreviewRequest(below, "main"));
        string[] Shown(JsonElement preview) => [.. preview.GetProperty("steps").EnumerateArray().Select(s => s[0].GetString()!)];

        var changes = await InvokeAsync(handler, GitCapabilityMethods.HistoryChanges, new GitHistoryChangesRequest(below, two));
        Assert.Equal(["below/a.txt M 2", "gone.txt D 0", "new.txt A 0"], changes.GetProperty("files").EnumerateArray()
            .Select(f => $"{f.GetProperty("path").GetString()} {f.GetProperty("status").GetString()} {f.GetProperty("parts").GetArrayLength()}"));
        Assert.Equal(["1 1 1 -1\n+caf\u00e9\n", "3 1 2 -3\n+three\n+four\n"], changes.GetProperty("files")[0].GetProperty("parts").EnumerateArray()
            .Select(p => $"{p.GetProperty("line")} {p.GetProperty("removed")} {p.GetProperty("added")} {p.GetProperty("text").GetString()}"));

        var before = await Look();
        Assert.True(before.GetProperty("canSplit").GetBoolean());
        var one = Shown(before)[0];
        var edit = new GitHistoryEditRequest(below, 0, "Split", [[one], [two + "/2"], [two + "/1"]], [], "feature",
            Splits: [new(two, [[new("below/a.txt", [1]), new("new.txt")]])]);
        GitHistorySplit[][] bad = [[new("short", [[new("a")]])], [new(two, [])], [new(two, [[]])], [new(two, [[new("")]])], [new(two, [[new("a", [-1])]])],
            [new(two, [[new("a", [])]])], [new(two, [[new("a")]]), new(two, [[new("b")]])],
            [new(two, [.. Enumerable.Repeat<IReadOnlyList<GitHistoryChoice>>([new("a")], GitHistoryPreviewService.MaxPieces + 1)])],
            [new(two, [[new("a", [.. Enumerable.Range(0, GitHistoryPreviewService.MaxChoices)])]])]];
        foreach (var splits in bad)
            await Assert.ThrowsAnyAsync<Exception>(() => InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit with { Splits = splits }));
        foreach (var name in new[] { two + "/0", two + "/01", two + "/x", two + "/", two + "/99", "/1" })
            await Assert.ThrowsAnyAsync<Exception>(() => InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit with { Steps = [[name]] }));
        // An agent's plan is about whole commits.
        await Assert.ThrowsAnyAsync<Exception>(() => InvokeAsync(handler, GitCapabilityMethods.HistoryTry, new GitHistoryTryRequest(below, "main", edit.Steps)));
        Assert.True((await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit)).GetProperty("accepted").GetBoolean());
        // A window that does not know about splits leaves them in the draft.
        await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit with { Version = 1, Splits = null });

        var shown = await Look();
        Assert.Equal([one, two + "/2", two + "/1"], Shown(shown));
        Assert.Equal("new.txt", shown.GetProperty("splits")[0].GetProperty("pieces")[0][1].GetProperty("path").GetString());
        var applied = await InvokeAsync(handler, GitCapabilityMethods.HistoryApply, new GitHistoryApplyRequest(below, shown.GetProperty("head").GetString()!,
            shown.GetProperty("ontoHash").GetString()!, shown.GetProperty("draft").GetProperty("version").GetInt64(), "main"));

        Assert.False(applied.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String);
        Assert.Equal("caf\u00e9\n2\n3", repo.Git("show", "HEAD~1:below/a.txt"));
        Assert.Equal("below/a.txt\nnew.txt", repo.Git("diff-tree", "-r", "--name-only", "HEAD~1", "HEAD"));
        Assert.Equal(repo.Git("rev-parse", two + "^{tree}"), repo.Git("rev-parse", "HEAD^{tree}"));
    }

    [SkippableFact]
    public async Task HistoryEdit_IsShownByThePreview_AndRefusedOnceTheDraftMoved()
    {
        InstalledGit.SkipUnlessItPreviews();
        using var rootTmp = TestTempDir.Create("git-history-edit");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            foreach (var name in new[] { "base", "one", "two" })
                RunGit(root, $"-c user.name=T -c user.email=t@example.com -c commit.gpgsign=false commit -q --allow-empty -m {name}");
            var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
            var handler = ProductionAuthorityHandler((_, _, _, _) => throw new InvalidOperationException("not this service"));
            var look = new GitHistoryPreviewRequest(child, "HEAD~2");
            var before = await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, look);
            var branch = before.GetProperty("branch").GetString();
            var hashes = before.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("hash").GetString()!).ToArray();
            Assert.Equal(0, before.GetProperty("draft").GetProperty("version").GetInt64());

            var edit = new GitHistoryEditRequest(root, 0, "Moved one up", [[hashes[1]], [hashes[0]]], [], branch,
                [new GitHistoryMessage(hashes[1], "Two\n\nWhy.")], [new GitHistoryAnswer("a b.txt", null, hashes[0], hashes[1], "text", "\uFEFFé\r\nx")]);
            var saved = await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit);
            var again = await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit);
            var after = await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, look);
            var version = saved.GetProperty("draft").GetProperty("version").GetInt64();
            // An older window does not send the answers, because it does not know them.
            var older = await InvokeAsync(handler, GitCapabilityMethods.HistoryEdit, edit with { Version = version, Name = "Older", Answers = null });
            var kept = await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, look);
            version = older.GetProperty("draft").GetProperty("version").GetInt64();
            var back = await InvokeAsync(handler, GitCapabilityMethods.HistoryGoTo, new GitHistoryGoToRequest(root, version, 0, branch));
            Assert.Equal(1, kept.GetProperty("answers").GetArrayLength());

            Assert.True(saved.GetProperty("accepted").GetBoolean());
            Assert.False(again.GetProperty("accepted").GetBoolean());
            Assert.Equal(saved.GetProperty("draft").GetProperty("version").GetInt64(), again.GetProperty("draft").GetProperty("version").GetInt64());
            Assert.Equal([hashes[1], hashes[0]], after.GetProperty("steps").EnumerateArray().Select(s => s[0].GetString()!));
            Assert.Equal("Two\n\nWhy.", Assert.Single(after.GetProperty("messages").EnumerateArray()).GetProperty("text").GetString());
            var answer = Assert.Single(after.GetProperty("answers").EnumerateArray());
            Assert.Equal(("a b.txt", hashes[1], "text", "\uFEFFé\r\nx"), (answer.GetProperty("path").GetString(),
                answer.GetProperty("commitHash").GetString(), answer.GetProperty("take").GetString(), answer.GetProperty("text").GetString()));
            Assert.Equal("two", after.GetProperty("rows")[1].GetProperty("message").GetString());
            Assert.Equal("Moved one up", after.GetProperty("draft").GetProperty("versions")[0].GetString());
            Assert.Equal(0, back.GetProperty("draft").GetProperty("at").GetInt32());

            var latest = back.GetProperty("draft").GetProperty("version").GetInt64();
            foreach (var bad in new[] { "HEAD", "--output=x", hashes[0].ToUpperInvariant(), hashes[1] })
            {
                var refused = await DispatchAsync(handler, GitCapabilityMethods.HistoryEdit,
                    edit with { Version = latest, Steps = [[hashes[1]], [bad]] }, CancellationToken.None);
                Assert.Equal(-32602, refused.GetProperty("error").GetProperty("code").GetInt32());
            }
            foreach (var bad in new GitHistoryMessage[][]
            {
                [new(new string('1', 40), "x")], [new(hashes[0], "x"), new(hashes[0], "y")], [new(hashes[0], " \n")],
                [new(hashes[0], "a\0b")], [new(hashes[0], new string('x', 64 * 1024 + 1))], [new(null!, "x")], [null!],
            })
            {
                var refused = await DispatchAsync(handler, GitCapabilityMethods.HistoryEdit,
                    edit with { Version = latest, Messages = bad }, CancellationToken.None);
                Assert.Equal(-32602, refused.GetProperty("error").GetProperty("code").GetInt32());
            }
            var good = new GitHistoryAnswer("a", null, hashes[0], hashes[1], "below");
            foreach (var bad in new GitHistoryAnswer[][]
            {
                [good, good], [null!], [good with { Path = "" }], [good with { BelowHash = "HEAD" }], [good with { Take = "ours" }], [good with { Take = "ask", Text = "x" }],
                [good with { Text = "x" }], [good with { Take = "text" }], [good with { Take = "text", Text = "a\0b" }],
                [good with { Take = "text", Text = new string('x', 512 * 1024 + 1) }],
            })
            {
                var refused = await DispatchAsync(handler, GitCapabilityMethods.HistoryEdit,
                    edit with { Version = latest, Answers = bad }, CancellationToken.None);
                Assert.Equal(-32602, refused.GetProperty("error").GetProperty("code").GetInt32());
            }
            var untouched = await InvokeAsync(handler, GitCapabilityMethods.HistoryPreview, look);
            Assert.Equal(latest, untouched.GetProperty("draft").GetProperty("version").GetInt64());
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task ProductionAuthority_StagesRootRelativePathsFromASubdirectoryCwd()
    {
        using var rootTmp = TestTempDir.Create("git-subdir-stage");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
            File.WriteAllText(Path.Combine(child, "file.txt"), "content");

            string? observedCwd = null;
            IReadOnlyList<string>? observedArgs = null;
            var realGit = new GitService();
            var handler = new GitRpcHandler(
                new GitService((_, args, cwd, _) => { observedCwd = cwd; observedArgs = args; return Task.FromResult(("", "", 0)); }),
                (_, _, _, _) => Task.FromResult((true, (string?)null)),
                (cwd, ct) => GitRpcHandler.AuthorizeCwd(realGit, cwd, ct));

            // What a widget panel spawned in `child` sends: its cwd plus the ROOT-relative path
            // `git status --porcelain=v2` reported. Run in `child`, `git add -- child/file.txt`
            // names a file that does not exist.
            var result = await InvokeAsync(handler, GitCapabilityMethods.Stage,
                new GitPathsRequest(child, ["child/file.txt"]));

            Assert.True(result.GetProperty("success").GetBoolean());
            Assert.NotNull(observedCwd);
            AssertSamePath(root, observedCwd!);
            Assert.NotNull(observedArgs);
            Assert.Contains("child/file.txt", observedArgs);
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task ProductionAuthority_RebasesCwdRelativePathsFromASubdirectoryCwd()
    {
        // The other caller: GitMessageHandler falls back to the SESSION's cwd, and a user whose
        // shell sits in `child` names files relative to it. Canonicalising cwd to the root
        // without touching the path made `file.txt` mean `<root>/file.txt` — a different file.
        using var rootTmp = TestTempDir.Create("git-subdir-relative");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(child, "nested")).FullName;
            File.WriteAllText(Path.Combine(child, "file.txt"), "content");
            File.WriteAllText(Path.Combine(nested, "deep.txt"), "content");
            File.WriteAllText(Path.Combine(root, "top.txt"), "content");

            var invocations = new List<(string? Cwd, IReadOnlyList<string> Args)>();
            var realGit = new GitService();
            var handler = new GitRpcHandler(
                new GitService((_, args, cwd, _) => { invocations.Add((cwd, args)); return Task.FromResult(("", "", 0)); }),
                (_, _, _, _) => Task.FromResult((true, (string?)null)),
                (cwd, ct) => GitRpcHandler.AuthorizeCwd(realGit, cwd, ct));

            // `paths`: cwd-relative, a nested one, and one reaching up to the root.
            await InvokeAsync(handler, GitCapabilityMethods.Stage,
                new GitPathsRequest(child, ["file.txt", "nested/deep.txt", "../top.txt"]));
            // `path`: the single-path shape (blame/diff/conflict).
            await InvokeAsync(handler, GitCapabilityMethods.Diff,
                new GitDiffRequest(child, Path: "file.txt"));

            Assert.All(invocations, i => AssertSamePath(root, i.Cwd!));

            static string Norm(string p) => p.Replace('\\', '/');
            var stageArgs = invocations[0].Args.Select(Norm).ToList();
            Assert.Contains("child/file.txt", stageArgs);
            Assert.Contains("child/nested/deep.txt", stageArgs);
            Assert.Contains("top.txt", stageArgs);
            Assert.DoesNotContain("file.txt", stageArgs);

            Assert.Contains("child/file.txt", invocations[1].Args.Select(Norm));
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task ProductionAuthority_DeletedAndRenamedSourcePathsAreNotDoubleRebased()
    {
        // The "names something root-relative but nothing cwd-relative" heuristic can only look
        // on disk for paths that still exist. A DELETION and a RENAME SOURCE exist under neither
        // reading, so `git status --porcelain=v2` reported `sub/gone.txt` from a caller in `sub`
        // used to become `sub/sub/gone.txt` and `git rm` failed with "pathspec did not match".
        // The index (and HEAD) is what still knows those paths.
        using var rootTmp = TestTempDir.Create("git-deleted-rebase");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            var sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
            File.WriteAllText(Path.Combine(sub, "gone.txt"), "content");
            File.WriteAllText(Path.Combine(sub, "old.txt"), "content");
            RunGit(root, "add -A");
            File.Delete(Path.Combine(sub, "gone.txt"));
            File.Move(Path.Combine(sub, "old.txt"), Path.Combine(sub, "new.txt"));

            IReadOnlyList<string>? observedArgs = null;
            var handler = ProductionAuthorityHandler((_, args, _, _) => { observedArgs = args; return Task.FromResult(("", "", 0)); });

            await InvokeAsync(handler, GitCapabilityMethods.Stage,
                new GitPathsRequest(sub, ["sub/gone.txt", "sub/old.txt"]));

            Assert.NotNull(observedArgs);
            var args = observedArgs!.Select(a => a.Replace('\\', '/')).ToList();
            Assert.Contains("sub/gone.txt", args);
            Assert.Contains("sub/old.txt", args);
            Assert.DoesNotContain("sub/sub/gone.txt", args);
            Assert.DoesNotContain("sub/sub/old.txt", args);
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task ProductionAuthority_DotDotWithinTheWorktreeStaysLegal()
    {
        // `..` from a subdirectory names the root, which is inside the worktree. Leaving it
        // unrewritten handed git a pathspec that escapes the (now root) cwd, so a previously
        // legal request started failing containment.
        using var rootTmp = TestTempDir.Create("git-dotdot-rebase");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            var sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
            Directory.CreateDirectory(Path.Combine(root, "other"));

            IReadOnlyList<string>? observedArgs = null;
            var handler = ProductionAuthorityHandler((_, args, _, _) => { observedArgs = args; return Task.FromResult(("", "", 0)); });

            await InvokeAsync(handler, GitCapabilityMethods.Stage,
                new GitPathsRequest(sub, ["..", "../other"]));

            Assert.NotNull(observedArgs);
            var args = observedArgs!.Select(a => a.Replace('\\', '/')).ToList();
            Assert.Contains(".", args);     // `..` resolved exactly to the root
            Assert.Contains("other", args); // a sibling of the caller's directory
            Assert.DoesNotContain("..", args);
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task ProductionAuthority_ContainmentIsTheWholeWorktree()
    {
        // Pins the deliberate widening documented on AuthorizeCwdDetailed: the authority is the
        // WORKTREE, not the requesting directory, so a caller in /repo/sub may name /repo/other/x
        // — consistent with the uid threat model, since the connecting user owns the worktree.
        // What it must still refuse is escaping the worktree at all.
        using var rootTmp = TestTempDir.Create("git-containment");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            var sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
            File.WriteAllText(Path.Combine(other, "x.txt"), "conflicted");

            var written = new List<(string Path, string Cwd)>();
            var realGit = new GitService();
            Func<string, CancellationToken, Task<GitRpcHandler.GitCwdAuthority?>> authority =
                async (cwd, ct) => await GitRpcHandler.AuthorizeCwdDetailed(realGit, cwd, ct);
            var handler = new GitRpcHandler(
                new GitService((_, _, _, _) => Task.FromResult(("", "", 0))),
                (path, cwd, _, _) => { written.Add((path, cwd)); return Task.FromResult((true, (string?)null)); },
                authority);

            // Inside the worktree, outside the caller's own directory: allowed.
            var allowed = await InvokeAsync(handler, GitCapabilityMethods.ResolveFile,
                new GitResolveFileRequest(sub, "../other/x.txt", "resolved"));
            Assert.True(allowed.GetProperty("success").GetBoolean());
            Assert.Single(written);
            Assert.Equal("other/x.txt", written[0].Path.Replace('\\', '/'));
            AssertSamePath(root, written[0].Cwd);

            // Outside the worktree: still refused, and nothing is written.
            var escaped = await DispatchAsync(handler, GitCapabilityMethods.ResolveFile,
                new GitResolveFileRequest(sub, "../../escape.txt", "resolved"), CancellationToken.None);
            Assert.True(escaped.TryGetProperty("error", out _));
            Assert.Single(written);
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(root)!, "escape.txt")));
        }
        finally { DeleteTree(root); }
    }

    [SkippableFact]
    public async Task ProductionAuthority_RebasesRelativePathsReachedThroughASymlinkedCwd()
    {
        // Path.GetFullPath does not resolve symlinks and git prints the PHYSICAL toplevel, so a
        // cwd reaching the worktree through a link (a symlinked home, macOS /tmp, a WSL mount)
        // never shared a prefix with the root: every relative path fell through unrebased and
        // `git add -- file.txt` staged <root>/file.txt instead of <root>/sub/file.txt. The
        // origin is now the root plus `git rev-parse --show-prefix`, which is git's own view.
        using var parentTmp = TestTempDir.Create("git-symlink-cwd");
        var parent = parentTmp.Path;
        var root = Directory.CreateDirectory(Path.Combine(parent, "real")).FullName;
        InitGit(root);
        var sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
        File.WriteAllText(Path.Combine(sub, "file.txt"), "content");

        var link = Path.Combine(parent, "link");
        try { Directory.CreateSymbolicLink(link, root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { Skip.If(true, $"Directory symlink creation unavailable: {ex.Message}"); }

        IReadOnlyList<string>? observedArgs = null;
        var handler = ProductionAuthorityHandler((_, args, _, _) => { observedArgs = args; return Task.FromResult(("", "", 0)); });

        await InvokeAsync(handler, GitCapabilityMethods.Stage,
            new GitPathsRequest(Path.Combine(link, "sub"), ["file.txt"]));

        Assert.NotNull(observedArgs);
        var args = observedArgs!.Select(a => a.Replace('\\', '/')).ToList();
        Assert.Contains("sub/file.txt", args);
        Assert.DoesNotContain("file.txt", args);
    }

    /// <summary>
    /// A handler wired to the REAL authority probe (root + <c>--show-prefix</c> + index), with
    /// the git dispatch itself faked so the arguments a request ends up with can be observed.
    /// </summary>
    private static GitRpcHandler ProductionAuthorityHandler(ProcessRunnerDelegate run)
    {
        var realGit = new GitService();
        Func<string, CancellationToken, Task<GitRpcHandler.GitCwdAuthority?>> authority =
            async (cwd, ct) => await GitRpcHandler.AuthorizeCwdDetailed(realGit, cwd, ct);
        return new GitRpcHandler(
            new GitService(run),
            (_, _, _, _) => Task.FromResult((true, (string?)null)),
            authority);
    }

    [Fact]
    public void RebaseRelativePaths_IsANoOpWhenTheCwdIsAlreadyTheRoot()
    {
        // Widget panels bind to RepoPath, which is the root; their root-relative paths must pass
        // through untouched — including ones for files that no longer exist (a staged deletion).
        using var rootTmp = TestTempDir.Create("git-rebase-noop");
        var root = rootTmp.Path;
        try
        {
            var node = new System.Text.Json.Nodes.JsonObject
            {
                ["cwd"] = root,
                ["paths"] = new System.Text.Json.Nodes.JsonArray("gone/deleted.txt", "src/a.cs"),
                ["path"] = "src/a.cs"
            };

            GitRpcHandler.RebaseRelativePaths(node, root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));

            Assert.Equal("gone/deleted.txt", node["paths"]![0]!.GetValue<string>());
            Assert.Equal("src/a.cs", node["paths"]![1]!.GetValue<string>());
            Assert.Equal("src/a.cs", node["path"]!.GetValue<string>());
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public void RebaseRelativePaths_LeavesAbsoluteAndEscapingPathsAlone()
    {
        using var rootTmp = TestTempDir.Create("git-rebase-escape");
        var root = rootTmp.Path;
        try
        {
            var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
            var absolute = Path.Combine(root, "abs.txt");
            var node = new System.Text.Json.Nodes.JsonObject
            {
                ["cwd"] = child,
                ["paths"] = new System.Text.Json.Nodes.JsonArray(absolute, "../../outside.txt")
            };

            GitRpcHandler.RebaseRelativePaths(node, child, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));

            // Absolute: not ours to reinterpret. Escaping: containment / git reject it downstream,
            // exactly as before; rewriting would only change WHICH error the caller sees.
            Assert.Equal(absolute, node["paths"]![0]!.GetValue<string>());
            Assert.Equal("../../outside.txt", node["paths"]![1]!.GetValue<string>());
        }
        finally { DeleteTree(root); }
    }

    [Fact]
    public async Task ConflictFile_RefusesFilesOverTheFileCapabilityLimitBeforeReading()
    {
        using var rootTmp = TestTempDir.Create("git-conflict-cap");
        var root = rootTmp.Path;
        try
        {
            // SetLength allocates lazily on NTFS/ext4, so this is a cheap way to make an
            // over-limit file without writing 50 MB.
            var big = Path.Combine(root, "big.txt");
            using (var fs = new FileStream(big, FileMode.CreateNew, FileAccess.Write))
                fs.SetLength(FileRpcHandler.MaxFileBytes + 1);

            var handler = new GitRpcHandler(new GitService(
                (_, _, _, _) => Task.FromResult(("", "", 0))));

            var response = await DispatchAsync(handler, GitCapabilityMethods.ConflictFile,
                new GitConflictRequest(root, "big.txt"), CancellationToken.None);

            var error = response.GetProperty("error");
            Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
            Assert.Contains("MB limit", error.GetProperty("message").GetString());
        }
        finally { DeleteTree(root); }
    }

    private static void AssertSamePath(string expected, string actual)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual)),
            comparison == StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionAuthority_RejectsNonRepositoryAndDeletedDirectoryWithoutDownstreamMutation(bool delete)
    {
        using var rootTmp = TestTempDir.Create("git-invalid-authority");
        var root = rootTmp.Path;
        if (delete) Directory.Delete(root);
        var ranMutatingGit = false;
        var wroteFile = false;
        var realGit = new GitService();
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) => { ranMutatingGit = true; return Task.FromResult(("", "", 0)); }),
            (_, _, _, _) => { wroteFile = true; return Task.FromResult((true, (string?)null)); },
            (cwd, ct) => GitRpcHandler.AuthorizeCwd(realGit, cwd, ct));

        var response = await DispatchAsync(handler, GitCapabilityMethods.ResolveFile,
            new GitResolveFileRequest(root, "file.txt", "content"), CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(ranMutatingGit);
        Assert.False(wroteFile);
        Assert.False(File.Exists(Path.Combine(root, "file.txt")));
    }

    [Fact]
    public void ResolveContainedChild_RejectsRootedAndLexicalTraversal()
    {
        using var rootTmp = TestTempDir.Create("git-child-root");
        var root = rootTmp.Path;
        using var outsideTmp = TestTempDir.Create("git-child-outside");
        var outside = outsideTmp.Path;
        Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, Path.GetFullPath(Path.Combine(outside, "file.txt"))));
        Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, Path.Combine("..", "file.txt")));
        var siblingPrefix = root + "-sibling";
        Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root,
            Path.GetRelativePath(root, Path.Combine(siblingPrefix, "file.txt"))));

        if (OperatingSystem.IsWindows())
        {
            Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, "C:file.txt"));
            Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, @"\\server\share\file.txt"));
            Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, @"..\file.txt"));
            Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, "../file.txt"));
            Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, @"folder/../../file.txt"));
        }
    }

    [SkippableFact]
    public void ResolveContainedChild_RejectsDirectorySymlink()
    {
        using var rootTmp = TestTempDir.Create("git-dir-link-root");
        var root = rootTmp.Path;
        using var outsideTmp = TestTempDir.Create("git-dir-link-outside");
        var outside = outsideTmp.Path;
        var link = Path.Combine(root, "escape");
        try { Directory.CreateSymbolicLink(link, outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        { Skip.If(true, $"Directory symlink creation unavailable: {ex.Message}"); }
        Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, Path.Combine("escape", "file.txt")));
    }

    [SkippableFact]
    public void ResolveContainedChild_RejectsFileSymlink()
    {
        using var rootTmp = TestTempDir.Create("git-file-link-root");
        var root = rootTmp.Path;
        using var outsideTmp = TestTempDir.Create("git-file-link-outside");
        var outside = outsideTmp.Path;
        var outsideFile = Path.Combine(outside, "outside.txt");
        File.WriteAllText(outsideFile, "outside");
        var link = Path.Combine(root, "file-link.txt");
        try { File.CreateSymbolicLink(link, outsideFile); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        { Skip.If(true, $"File symlink creation unavailable: {ex.Message}"); }
        Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, "file-link.txt"));
    }

    [SkippableFact]
    public void ResolveContainedChild_RejectsWindowsJunction()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows junctions are only available on Windows");
        using var rootTmp = TestTempDir.Create("git-junction-root");
        var root = rootTmp.Path;
        using var outsideTmp = TestTempDir.Create("git-junction-outside");
        var outside = outsideTmp.Path;
        var junction = Path.Combine(root, "junction");
        try
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{outside}\"")
            { WorkingDirectory = AppContext.BaseDirectory, CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true });
            process!.WaitForExit();
            Skip.If(process.ExitCode != 0, $"Junction creation unavailable: {process.StandardError.ReadToEnd()}");
            Assert.ThrowsAny<ArgumentException>(() => GitRpcHandler.ResolveContainedChild(root, Path.Combine("junction", "file.txt")));
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction);
        }
    }

    private static void InitGit(string directory) => RunGit(directory, "init --quiet");

    /// <summary>
    /// Removes a temp worktree. Loose objects under <c>.git/objects</c> are written read-only,
    /// and on Windows <see cref="Directory.Delete(string, bool)"/> refuses those, so a test that
    /// ran <c>git add</c> failed in its <c>finally</c> after every assertion had passed. Windows also refuses a
    /// folder another process holds for a moment: <see cref="TestTemp.TryDelete"/> tries again,
    /// and one that stays held (a git left running) still fails the test.
    /// </summary>
    private static void DeleteTree(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Assert.True(TestTemp.TryDelete(root), root + " is still held");
    }

    private static string ReadGit(string directory, string arguments)
    {
        var start = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git"), arguments)
            { WorkingDirectory = directory, RedirectStandardOutput = true, UseShellExecute = false };
        using var git = Process.Start(start)!;
        var said = git.StandardOutput.ReadToEnd();
        Assert.True(git.WaitForExit(TestTimeouts.Hang) && git.ExitCode == 0, arguments);
        return said;
    }

    /// <summary>Runs a real git command in <paramref name="directory"/> and fails the test if it errors.</summary>
    private static void RunGit(string directory, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git"), arguments)
        {
            WorkingDirectory = directory,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        process!.WaitForExit();
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }

    [Theory]
    [InlineData("ours")]
    [InlineData("--force")]
    [InlineData("")]
    public async Task CheckoutConflict_RejectsEverySideExceptOursOrTheirs(string side)
    {
        var ranGit = false;
        var authorized = false;
        var handler = new GitRpcHandler(
            new GitService((_, _, _, _) =>
            {
                ranGit = true;
                return Task.FromResult(("", "", 0));
            }),
            (_, _, _, _) => throw new InvalidOperationException("write must not run"),
            (_, _) => { authorized = true; return Task.FromResult("/repo"); });

        var response = await DispatchAsync(handler, GitCapabilityMethods.CheckoutConflict,
            new GitConflictRequest("/repo", "file.txt", side), CancellationToken.None);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(ranGit);
        Assert.False(authorized);
    }

    [Fact]
    public async Task Branches_UsesLegacyAheadBehindFieldNames()
    {
        const string sep = "\x1f";
        var line = $"*{sep}main{sep}abc123{sep}subject{sep}2026-01-02T03:04:05Z{sep}origin/main{sep}ahead 3, behind 2\n";
        var handler = new GitRpcHandler(new GitService((_, _, _, _) => Task.FromResult((line, "", 0))));

        var result = await InvokeAsync(handler, GitCapabilityMethods.Branches,
            new GitBranchesRequest("/repo"));
        var branch = result.GetProperty("branches")[0];

        Assert.Equal(3, branch.GetProperty("ahead").GetInt32());
        Assert.Equal(2, branch.GetProperty("behind").GetInt32());
        Assert.False(branch.TryGetProperty("aheadCount", out _));
        Assert.False(branch.TryGetProperty("behindCount", out _));
    }

    [Fact]
    public async Task RebaseState_FlattensLegacyActivePayload()
    {
        using var rootTmp = TestTempDir.Create("git-rebase-state");
        var root = rootTmp.Path;
        try
        {
            InitGit(root);
            RunGit(root, "-c user.name=t -c user.email=t@example.com -c commit.gpgsign=false commit --quiet --allow-empty -m base");
            RunGit(root, "branch -M main");
            var commit = File.ReadAllText(Path.Combine(root, ".git", "refs", "heads", "main")).Trim();
            var stateDir = Directory.CreateDirectory(Path.Combine(root, ".git", "rebase-merge")).FullName;
            File.WriteAllText(Path.Combine(stateDir, "interactive"), "");
            File.WriteAllText(Path.Combine(stateDir, "msgnum"), "2");
            File.WriteAllText(Path.Combine(stateDir, "end"), "5");
            File.WriteAllText(Path.Combine(stateDir, "stopped-sha"), commit);
            File.WriteAllText(Path.Combine(stateDir, "onto"), commit);
            var handler = new GitRpcHandler(new GitService());

            var result = await InvokeAsync(handler, GitCapabilityMethods.RebaseState,
                new GitCwdRequest(root));

            Assert.True(result.GetProperty("active").GetBoolean());
            Assert.True(result.GetProperty("isInteractive").GetBoolean());
            Assert.Equal(2, result.GetProperty("currentStep").GetInt32());
            Assert.Equal(5, result.GetProperty("totalSteps").GetInt32());
            Assert.False(result.TryGetProperty("state", out _));
            // Both replies that describe a rebase name its sides.
            Assert.Equal("base", result.GetProperty("currentSubject").GetString());
            Assert.Equal("base", result.GetProperty("ontoSubject").GetString());
            Assert.Equal("main", result.GetProperty("ontoName").GetString());
        }
        finally { DeleteTree(root); }
    }

    [Theory]
    [InlineData("git.merge", "main")]
    [InlineData("git.rebase", "main")]
    public async Task MergeAndRebase_UseLegacyConflictFields(string method, string target)
    {
        using var rootTmp = TestTempDir.Create("git-operation");
        var root = rootTmp.Path;
        try
        {
            var handler = new GitRpcHandler(new GitService((_, _, _, _) => Task.FromResult(("ok", "", 0))));
            object request = method == GitCapabilityMethods.Merge
                ? new GitMergeRequest(root, target)
                : new GitRebaseRequest(root, target);

            var result = await InvokeAsync(handler, method, request);

            Assert.True(result.GetProperty("success").GetBoolean());
            Assert.False(result.GetProperty("hasConflicts").GetBoolean());
            Assert.False(result.TryGetProperty("mergeState", out _));
            if (method == GitCapabilityMethods.Merge)
                Assert.Equal(0, result.GetProperty("conflictedFiles").GetArrayLength());
        }
        finally { DeleteTree(root); }
    }

    private static async Task<JsonElement> InvokeAsync(GitRpcHandler handler, string method, object parameters)
    {
        var response = await DispatchAsync(handler, method, parameters, CancellationToken.None);
        Assert.False(response.TryGetProperty("error", out _));
        return response.GetProperty("result");
    }

    private static async Task<JsonElement> DispatchAsync(GitRpcHandler handler, string method,
        object? parameters, CancellationToken cancellationToken)
    {
        var rawParameters = parameters is null ? null : JsonSerializer.Serialize(parameters);
        return await DispatchRawAsync(handler, method, rawParameters, cancellationToken);
    }

    private static async Task<JsonElement> DispatchRawAsync(GitRpcHandler handler, string method,
        string? rawParameters, CancellationToken cancellationToken, bool asWindow = true)
    {
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        if (asWindow) client.TryDeclareWindow();
        var requestJson = rawParameters is null
            ? $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":{JsonSerializer.Serialize(method)}}}"
            : $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":{JsonSerializer.Serialize(method)},\"params\":{rawParameters}}}";
        var request = JsonRpcProtocol.TryParseRequest(requestJson)!;
        await handler.HandleAsync(method, client, request, cancellationToken);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }
}
