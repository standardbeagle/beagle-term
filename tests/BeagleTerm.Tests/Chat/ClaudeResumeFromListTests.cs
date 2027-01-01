using BeagleTerm.Lifetimes;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The resume list of <c>/claude</c> chats end to end: an in-process daemon, <c>claudeconv.list</c> and <c>process.claudeResume</c>,
/// a git project, and the mock Claude CLI keeping its conversations as the real one does. Unix only; skips where node is missing.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ClaudeResumeFromListTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("claude-resume");
    private string Projects => Path.Combine(_temp.Path, "config", "projects");
    private string Repo => Path.Combine(_temp.Path, "app");
    public void Dispose() => _temp.Dispose();

    private static readonly string[] StreamArgs =
        ["--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--permission-prompt-tool", "stdio"];

    private string? FakeClaude()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh")) return null;
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "playwright", "fixtures", "mock-claude.js"));
        if (!File.Exists(script)) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"), Arguments = "--version",
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            });
            if (p is null || !p.WaitForExit(TestTimeouts.Hang) || p.ExitCode != 0) return null;
        }
        catch { return null; }
        var claude = Path.Combine(_temp.Path, "claude");
        File.WriteAllText(claude, $"#!/bin/sh\nMOCK_CLAUDE_PROJECTS='{Projects}' exec node '{script}' \"$@\"\n");
        File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return claude;
    }

    private static async Task GitAsync(string cwd, params string[] args)
    {
        string[] all = ["-C", cwd, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args];
        var r = await ProcessRunner.RunCappedAsync("git", all, CancellationToken.None,
            new ProcessRunner.Options { Timeout = TestTimeouts.Hang, NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
    }

    private static string? Method(JsonElement e) => e.TryGetProperty("method", out var m) ? m.GetString() : null;
    private static JsonElement Params(JsonElement e) => e.GetProperty("params");

    private static JsonElement Ok(JsonElement reply, string what)
    {
        Assert.False(reply.TryGetProperty("error", out var error), $"{what}: {error}");
        return reply.GetProperty("result");
    }

    private static string? Refused(JsonElement reply)
    {
        Assert.True(reply.TryGetProperty("error", out var error), $"should have been refused: {reply}");
        return error.GetProperty("data").GetProperty("reason").GetString();
    }

    private static string Output(DaemonWireClient client, string pid) => string.Concat(client.Notifications()
        .Where(e => Method(e) == "process.output" && Params(e).GetProperty("processId").GetString() == pid)
        .Select(e => Encoding.UTF8.GetString(Convert.FromBase64String(Params(e).GetProperty("data").GetString()!))));

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        using var timeout = TestTimeouts.HangToken();
        while (!condition())
        {
            if (timeout.IsCancellationRequested) throw new TimeoutException($"Timed out waiting for {what}");
            await Task.Delay(20, CancellationToken.None);
        }
    }

    /// <summary>One daemon, one project, one window.</summary>
    private sealed class Window(ClaudeResumeFromListTests test, Daemon server, DaemonWireClient client, string sm, string claude) : IAsyncDisposable
    {
        public Daemon Server => server;
        public DaemonWireClient Client => client;

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }

        public async Task<string> SpawnAsync(string cwd) => Ok(await client.RequestAsync("process.spawn", new
        {
            sessionManagerId = sm, command = claude, args = StreamArgs, usePty = false, cols = 80, rows = 24, cwd,
        }), "process.spawn").GetProperty("processId").GetString()!;

        public async Task SayAsync(string pid, string text)
        {
            var line = JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = text } }) + "\n";
            Ok(await client.RequestAsync("process.input", new
            {
                processId = pid, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(line)), turnStart = true,
            }), "process.input");
            await UntilAsync(() => Output(client, pid).Contains("\"text\":\"Echo: " + text), "the answer to " + text);
        }

        /// <summary>A chat in <paramref name="cwd"/> that said one thing; its process and its conversation.</summary>
        public async Task<(string Pid, string Id)> TalkAsync(string cwd, string text)
        {
            var pid = await SpawnAsync(cwd);
            await SayAsync(pid, text);
            await UntilAsync(() => server.ProcessHandlerForTests.ClaudeQueueForTest.SessionIdOf(pid) is not null, "the conversation's id");
            return (pid, server.ProcessHandlerForTests.ClaudeQueueForTest.SessionIdOf(pid)!);
        }

        public async Task CloseAsync(string pid)
        {
            Ok(await client.RequestAsync("process.kill", new { processId = pid }), "process.kill");
            await UntilAsync(() => !server.ProcessHandlerForTests.TryGetLiveProcess(pid, out _), "the chat's end");
        }

        public async Task<JsonElement> ListAsync(string? query = null, string? cursor = null, int? limit = null) =>
            Ok(await client.RequestAsync("claudeconv.list", new { cwd = test.Repo, query, cursor, limit }), "claudeconv.list");

        public Task<JsonElement> ResumeAsync(string id, string? folder = null, string? command = null) => client.RequestAsync("process.claudeResume",
            new { sessionManagerId = sm, sessionId = id, command = command ?? claude, args = StreamArgs, cwd = test.Repo, folder });

        public async Task<string> AttachAsync(JsonElement resumed)
        {
            Assert.Equal("resumed", resumed.GetProperty("status").GetString());
            var pid = resumed.GetProperty("chatProcessId").GetString()!;
            Ok(await client.RequestAsync("process.attach", new { processId = pid, sessionManagerId = sm }), "process.attach");
            return pid;
        }

        public int LiveClaudes => server.ProcessHandlerForTests.LiveProcesses().Count();
    }

    private async Task<Window> OpenAsync()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        Directory.CreateDirectory(Repo);
        await File.WriteAllTextAsync(Path.Combine(Repo, "a.txt"), "a\n");
        await GitAsync(Repo, "init", "-q", "-b", "main");
        await GitAsync(Repo, "add", "a.txt");
        await GitAsync(Repo, "commit", "-q", "-m", "first");
        var server = Daemon.CreateIsolatedForTests();
        server.ProcessHandlerForTests.ClaudeProjectsRoot = () => Projects;
        var client = await DaemonWireClient.ConnectAsync(server);
        var sm = Ok(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect").GetProperty("sessionManagerId").GetString()!;
        return new Window(this, server, client, sm, claude!);
    }

    private static JsonElement Row(JsonElement page, string id) =>
        Assert.Single(page.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == id);

    [SkippableFact]
    public async Task AClosedConversation_IsListed_AndGoesOnWithItsPast()
    {
        await using var w = await OpenAsync();
        var (pid, id) = await w.TalkAsync(Repo, "fix the login page");
        await w.CloseAsync(pid);

        var row = Row(await w.ListAsync(), id);
        Assert.Equal("fix the login page", row.GetProperty("title").GetString());
        Assert.Equal("closed", row.GetProperty("state").GetString());
        Assert.Equal(Repo, row.GetProperty("cwd").GetString());
        Assert.Equal("main", row.GetProperty("branch").GetString());
        Assert.True(row.GetProperty("folderExists").GetBoolean());

        var again = await w.AttachAsync(Ok(await w.ResumeAsync(id), "resume"));
        await UntilAsync(() => Output(w.Client, again).Contains("Resumed session: " + id), "the resumed CLI");
        Assert.Contains("fix the login page", Output(w.Client, again));
        Assert.Contains("\"detail\":\"Resumed here.\"", Output(w.Client, again));
        await w.SayAsync(again, "go on");
        var open = Row(await w.ListAsync(), id);
        Assert.Equal("open", open.GetProperty("state").GetString());
        Assert.Equal(again, open.GetProperty("processId").GetString());
    }

    /// <summary>It was answered with the chat that was just ending, and the window went to a chat that was not there any more.</summary>
    [SkippableFact]
    public async Task OneWhoseChatIsJustEnding_GoesOnOnceThatIsGone()
    {
        await using var w = await OpenAsync();
        var (pid, id) = await w.TalkAsync(Repo, "fix the login page");
        Assert.True(w.Server.ProcessHandlerForTests.TryGetLiveProcess(pid, out var ending));
        ending.MarkClosing(); // told to end, and not gone yet
        var resume = w.ResumeAsync(id);
        await Task.Delay(300);
        Assert.False(resume.IsCompleted, "it was answered while the chat was still ending");
        Assert.Equal(1, w.LiveClaudes);
        await w.CloseAsync(pid);
        Assert.NotEqual(pid, await w.AttachAsync(Ok(await resume, "resume")));
        Assert.Equal(1, w.LiveClaudes);
    }

    [SkippableFact]
    public async Task AnOpenConversation_IsPointedTo_NeverStartedTwice()
    {
        await using var w = await OpenAsync();
        var (pid, id) = await w.TalkAsync(Repo, "still at it");

        var there = Ok(await w.ResumeAsync(id), "resume of an open one");
        Assert.Equal("elsewhere", there.GetProperty("status").GetString());
        Assert.Equal("open", there.GetProperty("state").GetString());
        Assert.Equal(pid, there.GetProperty("processId").GetString());
        Assert.Equal(1, w.LiveClaudes);
    }

    [SkippableFact]
    public async Task TwoWindowsResumingOneConversation_StartOneCli()
    {
        await using var w = await OpenAsync();
        var (pid, id) = await w.TalkAsync(Repo, "one of a kind");
        await w.CloseAsync(pid);

        var replies = await Task.WhenAll(w.ResumeAsync(id), w.ResumeAsync(id), w.ResumeAsync(id));
        Assert.Single(replies, r => r.TryGetProperty("result", out var ok) && ok.GetProperty("status").GetString() == "resumed");
        Assert.Equal(1, w.LiveClaudes);
    }

    [SkippableFact]
    public async Task ARemovedWorktree_IsAskedAbout_AndMadeAgainOrLeft()
    {
        await using var w = await OpenAsync();
        var tree = Path.Combine(_temp.Path, ".worktrees", "app-thread-1");
        await GitAsync(Repo, "worktree", "add", "-q", "-b", "thread/1", tree);
        var (pid, id) = await w.TalkAsync(tree, "work in a copy");
        await w.CloseAsync(pid);
        await GitAsync(Repo, "worktree", "remove", "--force", tree);

        Assert.False(Row(await w.ListAsync(), id).GetProperty("folderExists").GetBoolean());
        var asked = Ok(await w.ResumeAsync(id), "resume without its folder");
        Assert.Equal("folder-gone", asked.GetProperty("status").GetString());
        Assert.True(asked.GetProperty("canRecreate").GetBoolean());
        Assert.Equal("thread/1", asked.GetProperty("branch").GetString());
        Assert.Equal(Repo, asked.GetProperty("project").GetString());
        Assert.Equal(0, w.LiveClaudes);
        Assert.False(Directory.Exists(tree));

        var again = Ok(await w.ResumeAsync(id, "recreate"), "resume in the worktree made again");
        Assert.Equal(tree, again.GetProperty("cwd").GetString());
        Assert.True(File.Exists(Path.Combine(tree, "a.txt")));
        // The branch was there before, and nobody had put down whose it is: no clean-up takes it, or its folder, once it is merged.
        Assert.Equal(EndKind.Outlives, w.Server.LifetimesForTests.Store.Get(Thing.Branch(Path.Combine(Repo, ".git"), "thread/1"))?.End.Kind);
        Assert.Equal(EndKind.Outlives, w.Server.LifetimesForTests.Store.Get(Thing.Worktree(tree))?.End.Kind);
        await w.CloseAsync(again.GetProperty("chatProcessId").GetString()!);

        await GitAsync(Repo, "worktree", "remove", "--force", tree);
        await GitAsync(Repo, "branch", "-D", "thread/1");
        Assert.False(Ok(await w.ResumeAsync(id), "no branch any more").GetProperty("canRecreate").GetBoolean());
        Assert.Equal("folder-gone", Refused(await w.ResumeAsync(id, "recreate")));
        var here = Ok(await w.ResumeAsync(id, "project"), "resume in the project folder");
        Assert.Equal(Repo, here.GetProperty("cwd").GetString());
        await w.CloseAsync(here.GetProperty("chatProcessId").GetString()!);
        // The choice is remembered: nothing is asked the next time.
        Assert.Equal(Repo, Row(await w.ListAsync(), id).GetProperty("cwd").GetString());
        Assert.Equal("resumed", Ok(await w.ResumeAsync(id), "resume again").GetProperty("status").GetString());
    }

    [SkippableFact]
    public async Task AWorktree_IsOnlyMadeAgainWhereOneWas_AndNeverOnABranchInUse()
    {
        await using var w = await OpenAsync();
        // A folder of the project itself, gone together with the branch it was on.
        await GitAsync(Repo, "checkout", "-q", "-b", "side");
        var part = Directory.CreateDirectory(Path.Combine(Repo, "part")).FullName;
        var (pid, id) = await w.TalkAsync(part, "in a part of the project");
        await w.CloseAsync(pid);
        Directory.Delete(part, recursive: true);
        await GitAsync(Repo, "checkout", "-q", "main");
        Assert.False(Ok(await w.ResumeAsync(id), "resume without its folder").GetProperty("canRecreate").GetBoolean());
        Assert.Equal("folder-gone", Refused(await w.ResumeAsync(id, "recreate")));
        Assert.False(Directory.Exists(part));

        var tree = Path.Combine(_temp.Path, ".worktrees", "app-thread-2");
        await GitAsync(Repo, "worktree", "add", "-q", "-b", "thread/2", tree);
        (pid, id) = await w.TalkAsync(tree, "work in a copy");
        await w.CloseAsync(pid);
        await GitAsync(Repo, "worktree", "remove", "--force", tree);
        await GitAsync(Repo, "worktree", "add", "-q", Path.Combine(_temp.Path, "other"), "thread/2");
        Assert.False(Ok(await w.ResumeAsync(id), "its branch is in use").GetProperty("canRecreate").GetBoolean());
    }

    [SkippableFact]
    public async Task AFinishedCopy_StaysUp_AndLeavesItsPlaceToOthers()
    {
        await using var w = await OpenAsync();
        var processes = w.Server.ProcessHandlerForTests;
        var slots = Assert.IsType<BacklogService>(processes.ThreadSlots);
        var (_, id) = await w.TalkAsync(Repo, "the original");
        var copy = await w.AttachAsync(Ok(await w.ResumeAsync(id, "copy"), "copy"));
        Assert.Equal(1, slots.ThreadCount);
        await w.SayAsync(copy, "another way");

        processes.ThreadRestAfter = TimeSpan.Zero;
        await using (var agent = await DaemonWireClient.ConnectAsync(w.Server))
            Ok(await agent.RequestAsync("process.reportActivity", new
            {
                processId = copy, callerToken = ProcessTokens.Issue(copy), state = "idle", lifecycle = "hook:Stop",
                background = new { tasks = Array.Empty<object>(), wakeups = 0, said = "All done." },
            }), "process.reportActivity");
        await processes.TickThreadRestsAsync();

        Assert.Equal(0, slots.ThreadCount);
        Assert.True(processes.TryGetLiveProcess(copy, out _), "no chat lists it as a thread, so nothing would start it again");
        Assert.Null(processes.ThreadRestsForTest.PhaseOf(copy));
    }

    [SkippableFact]
    public async Task AFork_GoesOnInTheSameFolder_BesideAnOriginalThatIsOpen()
    {
        await using var w = await OpenAsync();
        var (pid, id) = await w.TalkAsync(Repo, "the original");
        var file = Directory.GetFiles(Projects, id + ".jsonl", SearchOption.AllDirectories).Single();
        var before = await File.ReadAllTextAsync(file);

        var reply = Ok(await w.ResumeAsync(id, "fork"), "fork");
        var fork = await w.AttachAsync(reply);
        var forkId = reply.GetProperty("sessionId").GetString()!;
        Assert.NotEqual(id, forkId);
        Assert.Equal(Repo, reply.GetProperty("cwd").GetString());
        Assert.False(Directory.Exists(Path.Combine(_temp.Path, ".worktrees")));
        await UntilAsync(() => Output(w.Client, fork).Contains("the original"), "what the fork knows of the original");
        await w.SayAsync(fork, "another way");
        Assert.Equal(before, await File.ReadAllTextAsync(file));

        var page = await w.ListAsync();
        Assert.Equal(id, Row(page, forkId).GetProperty("parentId").GetString());
        Assert.Equal(pid, Row(page, id).GetProperty("processId").GetString());
    }

    [SkippableFact]
    public async Task ANameAndAPreview_ComeFromTheHost()
    {
        await using var w = await OpenAsync();
        var (pid, id) = await w.TalkAsync(Repo, "what is this");
        await w.CloseAsync(pid);
        var said = Ok(await w.Client.RequestAsync("claudeconv.preview", new { id }), "preview").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("text").GetString()).ToList();
        Assert.Equal("what is this", said[0]);
        var renamed = Ok(await w.Client.RequestAsync("claudeconv.rename", new { id, cwd = Repo, name = "Parser" }), "rename");
        Assert.Equal("Parser", renamed.GetProperty("title").GetString());
        Assert.Equal("Parser", Row(await w.ListAsync(), id).GetProperty("title").GetString());
        // Resumed, it keeps its name.
        await w.AttachAsync(Ok(await w.ResumeAsync(id), "resume"));
        Assert.Equal("Parser", Row(await w.ListAsync(), id).GetProperty("title").GetString());
        Assert.True((await w.Client.RequestAsync("claudeconv.rename", new { id, cwd = Repo, name = new string('x', 5000) })).TryGetProperty("error", out _));
        Assert.True((await w.Client.RequestAsync("claudeconv.preview", new { id = "../../etc/passwd" })).TryGetProperty("error", out _));
    }

    [SkippableFact]
    public async Task ACopy_WorksInItsOwnWorktree_AndLeavesTheOriginalAlone()
    {
        await using var w = await OpenAsync();
        var (pid, id) = await w.TalkAsync(Repo, "the original");
        var file = Directory.GetFiles(Projects, id + ".jsonl", SearchOption.AllDirectories).Single();
        var before = await File.ReadAllTextAsync(file);

        // Also while the original is open: it is not touched.
        var reply = Ok(await w.ResumeAsync(id, "copy"), "copy");
        var copy = await w.AttachAsync(reply);
        var copyId = reply.GetProperty("sessionId").GetString()!;
        Assert.NotEqual(id, copyId);
        Assert.StartsWith(Path.Combine(_temp.Path, ".worktrees", "app-thread-"), reply.GetProperty("cwd").GetString());
        await UntilAsync(() => Output(w.Client, copy).Contains("the original"), "what the copy knows of the original");
        await w.SayAsync(copy, "another way");
        Assert.Equal(before, await File.ReadAllTextAsync(file));

        var page = await w.ListAsync();
        Assert.Equal(id, Row(page, copyId).GetProperty("parentId").GetString());
        Assert.Equal(pid, Row(page, id).GetProperty("processId").GetString());

        // Closed and resumed, it is itself: not another copy.
        await w.CloseAsync(copy);
        var back = Ok(await w.ResumeAsync(copyId), "resume of the copy");
        Assert.Equal(copyId, back.GetProperty("sessionId").GetString());
        Assert.True(w.Server.ProcessHandlerForTests.TryGetLiveProcess(back.GetProperty("chatProcessId").GetString()!, out var live));
        Assert.DoesNotContain("--fork-session", live.Model.Args);
    }

    [SkippableFact]
    public async Task ARefusedResume_SaysSo_AndLeavesNothingRunning()
    {
        await using var w = await OpenAsync();
        var (pid, id) = await w.TalkAsync(Repo, "soon gone");
        await w.CloseAsync(pid);
        Assert.Equal("conversation-not-found", Refused(await w.ResumeAsync("3de68b43-0f5c-4a3e-9d2b-0123456789ab")));

        // The list has it, but this CLI looks in another place: it ends without an answer.
        var elsewhere = Path.Combine(_temp.Path, "moved");
        Directory.Move(Projects, elsewhere);
        w.Server.ProcessHandlerForTests.ClaudeProjectsRoot = () => elsewhere;
        Assert.Equal("not-resumed", Refused(await w.ResumeAsync(id)));
        await UntilAsync(() => w.LiveClaudes == 0, "the end of the CLI that had no conversation");
        Assert.Equal("closed", Row(await w.ListAsync(), id).GetProperty("state").GetString());
        Assert.Equal("not-resumed", Refused(await w.ResumeAsync(id, "copy")));
        Assert.Empty(Directory.Exists(Path.Combine(_temp.Path, ".worktrees")) ? Directory.GetDirectories(Path.Combine(_temp.Path, ".worktrees")) : []);
    }

    /// <summary>
    /// One that ends as it starts can be gone before the daemon speaks to it, or while it does. Which of them it is, is up
    /// to the machine, so it is asked many times: the answer is the same each time, never "Internal error".
    /// </summary>
    [SkippableFact]
    public async Task ACliThatEndsAtOnce_IsARefusalToo()
    {
        await using var w = await OpenAsync();
        var (pid, id) = await w.TalkAsync(Repo, "cannot be read");
        await w.CloseAsync(pid);
        var gone = Path.Combine(Directory.CreateDirectory(Path.Combine(_temp.Path, "gone")).FullName, "claude");
        await File.WriteAllTextAsync(gone, "#!/bin/sh\nexit 1\n");
        File.SetUnixFileMode(gone, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var refusals = new List<string>();
        for (var i = 0; i < 60; i++)
            refusals.Add((await w.ResumeAsync(id, command: gone)).GetProperty("error").GetProperty("message").GetString()!);

        Assert.Equal(["Claude could not resume this conversation. Nothing in it was changed."], refusals.Distinct());
        await UntilAsync(() => w.LiveClaudes == 0, "the end of the CLIs that had no conversation");
    }
}
