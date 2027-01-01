using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Utilities;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Removing a worktree whose worker still runs or whose folder a program holds. States: docs/states/task-finish.md.
/// </summary>
public sealed partial class GitWorktreeRpcTests
{
    private readonly GitWorktreeOps _ops = new(new GitService()) { DeleteRetries = 0 };

    private async Task<string> Worktree(string name)
    {
        var path = Wt(name);
        Assert.True((await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path, branch = "task/" + name })).GetProperty("success").GetBoolean());
        return path;
    }

    private async Task<JsonElement> Remove(string path, Func<Task<bool>>? endWorker = null, params string[] acknowledge) =>
        JsonSerializer.SerializeToElement(await _ops.RemoveAsync(_main, _main, path, acknowledge, endWorker, CancellationToken.None));

    private static bool Success(JsonElement r) => r.GetProperty("success").GetBoolean();
    private static string? Reason(JsonElement r) => r.TryGetProperty("reason", out var reason) ? reason.GetString() : null;
    private static string[] WouldLose(JsonElement r) => r.GetProperty("wouldLose").EnumerateArray().Select(x => x.GetString()!).ToArray();
    private bool Listed(string path) => Git(_main, "worktree", "list", "--porcelain").Contains("/" + Path.GetFileName(path) + "\n", StringComparison.Ordinal);

    [Fact]
    public async Task AWorkerThatIsSlowToEnd_IsWaitedFor_BeforeAnythingIsDeleted()
    {
        var a = await Worktree("slow");
        var asked = new TaskCompletionSource();
        var gone = new TaskCompletionSource<bool>();
        var removal = Remove(a, () => { asked.SetResult(); return gone.Task; });

        await asked.Task.WaitAsync(TestTimeouts.Hang);
        Assert.False(removal.IsCompleted);
        Assert.True(File.Exists(Path.Combine(a, "a.txt")));
        Assert.True(Listed(a));

        gone.SetResult(true);
        Assert.True(Success(await removal));
        Assert.False(Directory.Exists(a));
        Assert.False(Listed(a));
    }

    /// <summary>A program that runs until the test ends it. Only Windows keeps the folder it runs in from being deleted.</summary>
    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task ARemovalWhileAProgramHoldsTheFolder_WorksOnceItHasEnded_OnWindows()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "only Windows keeps the folder a program runs in");
        var a = Wt("ten");
        await Ok(GitCapabilityMethods.WorktreeAdd, new { cwd = _main, path = a, branch = "task/ten" });
        using var program = Process.Start(new ProcessStartInfo(LaunchDirectory.Program("ping"), "-n 300 127.0.0.1")
            { WorkingDirectory = a, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;

        JsonElement held;
        try { held = await Call(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a }); }
        finally { program.Kill(); }
        Assert.False(held.TryGetProperty("result", out var first) && first.GetProperty("success").GetBoolean(), held.ToString());
        Assert.True(Directory.Exists(a));

        await program.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        var again = await Call(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a });
        Assert.True(again.TryGetProperty("result", out var second) && second.GetProperty("success").GetBoolean(), again.ToString());
        Assert.False(Directory.Exists(a));
        Assert.DoesNotContain("task/ten", Git(_main, "worktree", "list"));
    }

    [Fact]
    public async Task AWorkerThatDoesNotEnd_LeavesTheWorktreeWhole_AndTheNextRemovalWorks()
    {
        var a = await Worktree("stuck");
        Assert.Equal("in-use", Reason(await Remove(a, () => Task.FromResult(false))));
        Assert.True(File.Exists(Path.Combine(a, "a.txt")));
        Assert.True((await Ok(GitCapabilityMethods.WorktreeStatus, new { cwd = _main, path = a })).GetProperty("clean").GetBoolean());

        Assert.True(Success(await Remove(a, () => Task.FromResult(true))));
    }

    [Fact]
    public async Task UnsavedWorkNobodyAgreedToLose_LeavesTheWorkerRunning()
    {
        var a = await Worktree("unsaved");
        File.WriteAllText(Path.Combine(a, "new.txt"), "x");
        Func<Task<bool>> never = () => throw new InvalidOperationException("the worker was ended");

        Assert.Equal(["untracked"], WouldLose(await Remove(a, never)));
        // An acknowledgement of something else is no agreement either.
        Assert.Equal(["untracked"], WouldLose(await Remove(a, never, "dirty")));
        Assert.True(File.Exists(Path.Combine(a, "new.txt")));
        Assert.True(Success(await Remove(a, () => Task.FromResult(true), "untracked")));
    }

    [Fact]
    public async Task WhatTheWorkerWritesWhileItEnds_IsNotDeleted()
    {
        var a = await Worktree("late");
        var late = await Remove(a, () => { File.WriteAllText(Path.Combine(a, "late.txt"), "x"); return Task.FromResult(true); });
        Assert.Equal(["untracked"], WouldLose(late));
        Assert.True(File.Exists(Path.Combine(a, "late.txt")));
        Assert.True(Listed(a));
    }

    [SkippableFact]
    public async Task ARemovalThatFailedHalfway_IsFinishedByTheNext_AndNewWorkInItIsStillAskedAbout()
    {
        Skip.If(!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess, "root deletes from a read-only folder");
        Directory.CreateDirectory(Path.Combine(_main, "held"));
        File.WriteAllText(Path.Combine(_main, "held", "h.txt"), "h\n");
        File.WriteAllText(Path.Combine(_main, ".gitignore"), "zz-built/\n");
        for (var i = 0; i < 20; i++) File.WriteAllText(Path.Combine(_main, $"f{i}.txt"), "x\n");
        Git(_main, "add", "."); Git(_main, "commit", "-q", "-m", "held");
        var a = await Worktree("half");
        Directory.CreateDirectory(Path.Combine(a, "zz-built"));
        File.WriteAllText(Path.Combine(a, "zz-built", "h.txt"), "built\n");

        using (Hold(Path.Combine(a, "zz-built")))
        using (Hold(Path.Combine(a, "held")))
        {
            Assert.Equal("in-use", Reason(await Remove(a)));
            Assert.True(File.Exists(Path.Combine(a, "held", "h.txt")));
            Assert.True(Listed(a));
            // Neither the files the removal deleted nor what git ignored is work of the user's.
            Assert.True((await Ok(GitCapabilityMethods.WorktreeStatus, new { cwd = _main, path = a })).GetProperty("clean").GetBoolean());
        }

        File.WriteAllText(Path.Combine(a, "since.txt"), "x");
        Assert.Equal(["untracked"], WouldLose(await Remove(a)));
        File.Delete(Path.Combine(a, "since.txt"));

        Assert.True(Success(await Remove(a)));
        Assert.False(Directory.Exists(a));
        Assert.False(Listed(a));
    }

    /// <summary>Keeps what is in a folder from being deleted: an open file on Windows, a folder that can't be written elsewhere.</summary>
    private static IDisposable Hold(string folder)
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(Path.Combine(folder, "h.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return new Release(() => File.SetUnixFileMode(folder, mode));
    }

    private sealed class Release(Action release) : IDisposable { public void Dispose() => release(); }

    [Fact]
    public async Task AnEmptiedFolder_IsRemoved_ButOneThatIsNotTheWorktreeAnyMore_NeverIs()
    {
        // All that is left when a program had only the folder itself open.
        var emptied = await Worktree("emptied");
        Empty(emptied);
        Assert.True((await Ok(GitCapabilityMethods.WorktreeStatus, new { cwd = _main, path = emptied })).GetProperty("clean").GetBoolean());
        Assert.True(Success(await Remove(emptied)));
        Assert.False(Directory.Exists(emptied));

        // Git still lists the path, and something else stands there.
        var clone = await Worktree("clone");
        Empty(clone);
        Git(clone, "init", "-q", "-b", "other");
        Git(clone, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "--allow-empty", "-m", "own");
        Assert.False(Success(await Remove(clone)));
        Assert.True(Directory.Exists(Path.Combine(clone, ".git")));

        var plain = await Worktree("plain");
        Empty(plain);
        File.WriteAllText(Path.Combine(plain, "keep"), "x");
        Assert.False(Success(await Remove(plain)));
        Assert.True(File.Exists(Path.Combine(plain, "keep")));
    }

    private static void Empty(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder)) { File.SetAttributes(file, FileAttributes.Normal); File.Delete(file); }
        foreach (var child in Directory.EnumerateDirectories(folder)) Directory.Delete(child, recursive: true);
    }

    [Fact]
    public async Task AReadOnlyFile_AndALinkOutOfTheWorktree_AreDeletedWithoutTouchingWhatTheLinkNames()
    {
        var outside = Directory.CreateDirectory(Wt("outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep"), "x");
        File.WriteAllText(Path.Combine(_main, ".gitignore"), "ignored/\n");
        Git(_main, "add", "."); Git(_main, "commit", "-q", "-m", "ignore");
        var a = await Worktree("links");
        var ignored = Directory.CreateDirectory(Path.Combine(a, "ignored")).FullName;
        File.WriteAllText(Path.Combine(ignored, "ro"), "x");
        File.SetAttributes(Path.Combine(ignored, "ro"), FileAttributes.ReadOnly);
        try { Directory.CreateSymbolicLink(Path.Combine(ignored, "link"), outside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* no symlink privilege on this machine */ }

        Assert.True(Success(await Remove(a)));
        Assert.False(Directory.Exists(a));
        Assert.True(File.Exists(Path.Combine(outside, "keep")));
    }

    [Fact]
    public async Task AWorktreeWithASubmodule_IsKept_AndItsWorkerToo()
    {
        var head = Git(_main, "rev-parse", "HEAD").Trim();
        Git(_main, "update-index", "--add", "--cacheinfo", $"160000,{head},sub");
        Git(_main, "commit", "-q", "-m", "sub");
        var a = await Worktree("sub");
        Assert.False(Success(await Remove(a, () => throw new InvalidOperationException("the worker was ended"))));
        Assert.True(File.Exists(Path.Combine(a, "a.txt")));
        Assert.True(Listed(a));
    }

    [Fact]
    public async Task CommitsOfASubmoduleThatTheBranchNoLongerHas_AreNotDeleted()
    {
        var a = await Worktree("gone-sub");
        // Where git keeps the repository of a submodule that was used in this worktree.
        var kept = Directory.CreateDirectory(Path.Combine(Git(a, "rev-parse", "--absolute-git-dir").Trim(), "modules", "sub")).FullName;
        Assert.False(Success(await Remove(a)));
        Assert.True(Directory.Exists(kept));
        Assert.True(File.Exists(Path.Combine(a, "a.txt")));
    }

    [SkippableFact]
    public async Task WhatIsSavedBetweenTwoAttempts_IsAskedAbout()
    {
        Skip.If(!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess, "root deletes from a read-only folder");
        var a = await Worktree("saved");
        var ops = new GitWorktreeOps(new GitService()) { DeleteRetries = 40 };
        Directory.CreateDirectory(Path.Combine(a, "held"));
        File.WriteAllText(Path.Combine(a, "held", "h.txt"), "h\n");
        Git(a, "add", "."); Git(a, "commit", "-q", "-m", "held");
        using var held = Hold(Path.Combine(a, "held"));
        var marker = Path.Combine(Git(a, "rev-parse", "--absolute-git-dir").Trim(), GitWorktreeOps.RemovingMarker);
        var removal = ops.RemoveAsync(_main, _main, a, null, null, CancellationToken.None);
        while (!File.Exists(marker) && !removal.IsCompleted) await Task.Delay(10);
        await Task.Delay(200); // the first attempt is over, and the next is 500 ms after it
        File.WriteAllText(Path.Combine(a, "saved.txt"), "x");

        Assert.Equal(["untracked"], WouldLose(JsonSerializer.SerializeToElement(await removal)));
        Assert.True(File.Exists(Path.Combine(a, "saved.txt")));
    }

    [Fact]
    public async Task ARemovalWhoseAnswerWasLost_IsDoneWhenAskedAgain_AndAForeignFolderStillIsNot()
    {
        var a = await Worktree("answered");
        Assert.True(Success(await Remove(a)));
        Assert.True((await Ok(GitCapabilityMethods.WorktreeStatus, new { cwd = _main, path = a })).GetProperty("missing").GetBoolean());
        Assert.True(Success(await Remove(a)));

        Directory.CreateDirectory(a);
        File.WriteAllText(Path.Combine(a, "keep"), "x");
        await Assert.ThrowsAsync<ArgumentException>(() => Remove(a));
        Assert.True(File.Exists(Path.Combine(a, "keep")));
    }

    /// <summary>
    /// The daemon's own terminal, in the worktree. On Windows nobody can delete the folder it runs in, and the removal is asked
    /// for while it runs: git then forgot the worktree and left the folder.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheDaemonEndsTheWorkerItIsNamed_AndRemovesItsFolder()
    {
        var a = await Worktree("worker");
        await using var server = Daemon.CreateIsolatedForTests();
        await using var window = await DaemonWireClient.ConnectAsync(server);
        var worker = await SpawnWorkerAsync(window, a);

        // Another client can't end it by way of its worktree.
        await using (var other = await DaemonWireClient.ConnectAsync(server))
        {
            var foreign = await other.RequestAsync(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a, workerProcessId = worker });
            Assert.True(foreign.TryGetProperty("error", out _), foreign.ToString());
            Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(worker, out _));
            Assert.True(File.Exists(Path.Combine(a, "a.txt")));
        }

        var removed = await window.RequestAsync(GitCapabilityMethods.WorktreeRemove, new { cwd = _main, path = a, workerProcessId = worker });
        Assert.True(removed.TryGetProperty("result", out var result) && Success(result), removed.ToString());
        Assert.False(Directory.Exists(a));
        Assert.False(Listed(a));
        Assert.False(server.ProcessHandlerForTests.TryGetLiveProcess(worker, out _));
    }

    private static async Task<string> SpawnWorkerAsync(DaemonWireClient client, string cwd)
    {
        var sm = await client.RequestAsync("sm.connect", new { connectionKind = "local" });
        var (command, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "ping -n 600 127.0.0.1" })
            // Ignores the polite end, as an agent that is slow to close does.
            : ("/bin/sh", new[] { "-c", "trap '' HUP TERM; while :; do sleep 1; done" });
        var spawned = await client.RequestAsync("process.spawn", new
        {
            sessionManagerId = sm.GetProperty("result").GetProperty("sessionManagerId").GetString(), command, args, cols = 80, rows = 24, cwd,
        });
        Assert.True(spawned.TryGetProperty("result", out var result), spawned.ToString());
        return result.GetProperty("processId").GetString()!;
    }
}
