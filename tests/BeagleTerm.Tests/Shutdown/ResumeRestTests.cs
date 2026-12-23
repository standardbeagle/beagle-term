using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// What a server replace cut off beyond the terminals a window shows, under the one ledger and the one rule
/// (<see cref="ShutdownLedger"/>): operations no desktop shows are re-run by the daemon (once, attempt counted,
/// <c>--once</c> honoured, a waiter on the old id redirected); PowerShell commands are re-run in the new session with
/// a marker; agent chats resume and continue only when they were unfinished; a Claude inside a shell is resumed in the
/// restarted shell.
/// </summary>
public sealed class ResumeRestTests : IDisposable
{
    private readonly TestTempDir _dirTemp = TestTempDir.Create("resume-rest-test");
    private string _dir => _dirTemp.Path;
    private string LedgerPath => Path.Combine(_dir, ShutdownLedger.FileName);

    public void Dispose()
    {
        _dirTemp.Dispose();
    }

    private ShutdownLedger Daemon(string instance) => new(LedgerPath, instance) { AutoRestart = true, ExtraNoRerun = "" };

    private static JsonElement Spawn(object o) => JsonSerializer.SerializeToElement(o);

    private static LedgerTerminal Operation(string id, string line, bool once = false, int attempt = 1,
        IReadOnlyList<string>? prior = null, bool endsWithParent = false) =>
        new(id, ActivityClassifier.Working, null, line, once)
        {
            Relaunch = OperationRelaunch.SpecOf(Spawn(new { command = line.Split(' ')[0], args = line.Split(' ').Skip(1).ToArray(), launch = "operation", once })),
            Attempt = attempt,
            PriorOperationIds = prior,
            EndsWithParent = endsWithParent,
        };

    // ---- operations ------------------------------------------------------------------------------------------

    /// <summary>The spawn a re-run keeps is what was asked: never who asked, which request, or the parent link.</summary>
    [Fact]
    public void TheKeptSpawn_DropsIdentityRequestAndParent()
    {
        var spec = OperationRelaunch.SpecOf(Spawn(new
        {
            sessionManagerId = "sm-old",
            correlationId = "c-1",
            callerToken = "secret-token",
            command = "tman",
            args = new[] { "gate" },
            cwd = "/work",
            secrets = new[] { "GITHUB_TOKEN" },
            env = new Dictionary<string, string> { ["BEAGLE_REPORT_TO"] = "%3", ["BEAGLE_X"] = "1" },
            launch = "operation",
        }))!.Value;
        var text = spec.GetRawText();
        Assert.Equal("tman", spec.GetProperty("command").GetString());
        Assert.Equal("GITHUB_TOKEN", spec.GetProperty("secrets")[0].GetString());
        Assert.Equal("1", spec.GetProperty("env").GetProperty("BEAGLE_X").GetString());
        Assert.DoesNotContain("sm-old", text);
        Assert.DoesNotContain("c-1", text);
        Assert.DoesNotContain("secret-token", text);
        Assert.DoesNotContain("BEAGLE_REPORT_TO", text);
    }

    /// <summary>
    /// An operation no desktop shows is re-run once by the next daemon, through its own spawn naming the cut-off run,
    /// and the new run is attempt 2. A daemon after that finds nothing to re-run.
    /// </summary>
    [Fact]
    public async Task AnOperation_IsReRunOnce_AsTheNextAttempt()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "tman gate")]);
        var next = Daemon("new");
        var calls = new List<(string Method, string Params)>();
        var adopted = new List<(string NewId, LedgerDecision Decision)>();

        Task<JsonElement> Call(string method, object p)
        {
            var json = JsonSerializer.Serialize(p);
            calls.Add((method, json));
            if (method == "sm.connect") return Task.FromResult(Spawn(new { sessionManagerId = "sm-cli" }));
            // The real spawn takes the record it continues (process.spawn {continueOf}).
            next.Take(JsonDocument.Parse(json).RootElement.GetProperty("continueOf").GetString()!);
            return Task.FromResult(Spawn(new { processId = "p-new" }));
        }

        await OperationRelaunch.RunAsync(next, new HashSet<string>(), Call, (id, d) => adopted.Add((id, d)), CancellationToken.None);

        var spawn = Assert.Single(calls, c => c.Method == "process.spawn");
        var sp = JsonDocument.Parse(spawn.Params).RootElement;
        Assert.Equal("tman", sp.GetProperty("command").GetString());
        Assert.Equal("gate", sp.GetProperty("args")[0].GetString());
        Assert.Equal("sm-cli", sp.GetProperty("sessionManagerId").GetString());
        Assert.Equal("p-op", sp.GetProperty("continueOf").GetString());
        var (newId, decision) = Assert.Single(adopted);
        Assert.Equal("p-new", newId);
        Assert.Equal(2, decision.NextAttempt);

        // Once: taken, so nothing is left for this daemon or the next.
        calls.Clear();
        await OperationRelaunch.RunAsync(next, new HashSet<string>(), Call, (_, _) => { }, CancellationToken.None);
        Assert.Empty(calls);
        Assert.Empty(Daemon("third").PendingRelaunches());
    }

    /// <summary>A run that was itself a re-run counts on: attempt 3, and it carries every earlier run's id.</summary>
    [Fact]
    public void TheAttemptCounter_CarriesAcrossReplaces()
    {
        Daemon("second").Record(ShutdownPlanner.ActionReplace, [Operation("p-2", "dotnet test", attempt: 2, prior: ["op-p-1"])]);
        var d = Assert.Single(Daemon("third").PendingRelaunches());
        Assert.Equal(2, d.Attempt);
        Assert.Equal(3, d.NextAttempt);
        Assert.Equal(["op-p-1"], d.PriorOperationIds);
        Assert.Equal("restarted after server replace (attempt 3)", OperationRelaunch.Note(d.NextAttempt));
    }

    /// <summary><c>op start --once</c>, a deploy, and an operation ending with its (gone) parent are never re-run.</summary>
    [Theory]
    [InlineData("tman gate", true, false, "run-once")]
    [InlineData("tman push-win", false, false, "not-rerunnable")]
    [InlineData("tman gate", false, true, "ends-with-parent")]
    public async Task OnceDeploysAndChildren_AreNotReRun(string line, bool once, bool endsWithParent, string why)
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", line, once, endsWithParent: endsWithParent)]);
        var next = Daemon("new");
        var step = Assert.Single(OperationRelaunch.Plan(next.PendingRelaunches(), new HashSet<string>()));
        Assert.False(step.Relaunch);
        Assert.Equal(why, step.Why);

        var spawned = false;
        await OperationRelaunch.RunAsync(next, new HashSet<string>(),
            (m, _) => { spawned |= m == "process.spawn"; return Task.FromResult(Spawn(new { })); }, (_, _) => { }, CancellationToken.None);
        Assert.False(spawned);
        Assert.Empty(next.PendingRelaunches());
    }

    /// <summary>One a desktop shows is the window's to restart, and the record stays for its verdict: never both.</summary>
    [Fact]
    public void AnOperationShownOnADesktop_IsLeftToTheWindow()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "tman gate")]);
        var next = Daemon("new");
        var step = Assert.Single(OperationRelaunch.Plan(next.PendingRelaunches(), new HashSet<string> { "p-op" }));
        Assert.False(step.Relaunch);
        Assert.Equal("shown-on-a-desktop", step.Why);
        Assert.Empty(OperationRelaunch.Plan(next.PendingRelaunches(), null).Where(s => s.Relaunch));
        Assert.NotNull(next.Peek("p-op"));
    }

    /// <summary>A waiter on the cut-off run's id gets the new run, which says which attempt it is.</summary>
    [Fact]
    public async Task AWaiterOnTheOldId_GetsTheNewRun()
    {
        var store = new OperationStore();
        var op = store.Begin("process", "p-new", "sm-cli", "tman");
        store.Redirect(["op-p-1", "op-p-2"], op.Id, attempt: 3);

        var viaOld = store.Get("op-p-1");
        Assert.Same(op, viaOld);
        Assert.Same(op, store.Get("op-p-2"));
        Assert.True(store.IsRedirected("op-p-1"));
        Assert.Equal(3, op.Attempt);
        Assert.Equal("op-p-1", op.RestartedFrom);

        var waiting = store.WaitAsync(viaOld!, TestTimeouts.Hang, CancellationToken.None);
        store.Complete("p-new", 0, "ok");
        Assert.True(await waiting.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(OperationStore.States.Exited, store.Get("op-p-1")!.State);
    }

    // ---- PowerShell commands ---------------------------------------------------------------------------------

    private static LedgerTerminal Exec(string executionId, string command, bool interactive = false) =>
        new(LedgerKinds.ExecId(executionId), ActivityClassifier.Working, null, command) { Kind = LedgerKinds.Exec, Interactive = interactive };

    /// <summary>A command still running is re-run once; an interactive one and a push never are.</summary>
    [Fact]
    public void ACommand_IsReRunOnce_UnlessInteractiveOrNotReRunnable()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace,
            [Exec("x-1", "tman gate"), Exec("x-2", "vim notes.md", interactive: true), Exec("x-3", "git push origin main")]);
        var next = Daemon("new");

        Assert.Equal((true, "cut-off"), (next.PeekExec("x-1")!.Restart, next.PeekExec("x-1")!.Why));
        Assert.Equal((false, "interactive"), (next.PeekExec("x-2")!.Restart, next.PeekExec("x-2")!.Why));
        Assert.Equal((false, "not-rerunnable"), (next.PeekExec("x-3")!.Restart, next.PeekExec("x-3")!.Why));

        Assert.NotNull(next.TakeExec("x-1"));
        Assert.Null(next.TakeExec("x-1"));
        Assert.Null(next.TakeExec("x-2"));
        Assert.Null(next.TakeExec("x-3"));
    }

    /// <summary>
    /// The re-run's start takes the record once and marks the timeline with what it replaces; a second window asking
    /// is refused and marks nothing.
    /// </summary>
    [Fact]
    public void TheReRun_IsMarkedInTheTranscript_Once()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Exec("x-1", "tman gate")]);
        var next = Daemon("new");
        var console = new ConsoleProcess("sm-new");

        var taken = SmRpcHandler.BeginRerun(next, console, "x-1");
        Assert.NotNull(taken);
        var marker = Assert.Single(console.GetHistory(), e => e.Kind == HistoryEntryKind.System);
        var data = JsonSerializer.SerializeToElement(marker.Data);
        Assert.Equal(SmRpcHandler.RerunEvent, data.GetProperty("event").GetString());
        Assert.Equal("x-1", data.GetProperty("rerunOf").GetString());
        Assert.Equal("old", data.GetProperty("previousDaemonInstanceId").GetString());

        Assert.Null(SmRpcHandler.BeginRerun(next, console, "x-1"));
        Assert.Single(console.GetHistory(), e => e.Kind == HistoryEntryKind.System);
    }

    /// <summary>The next daemon's seed names the commands still open at the cut, which the ledger then answers for.</summary>
    [Fact]
    public async Task TheSeed_NamesTheCommandsStillOpen()
    {
        await using var store = new TranscriptStore(Path.Combine(_dir, "transcripts"));
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(store, "key", new TranscriptHeader { Command = "Local", DaemonInstanceId = "d-1" });
        first.AppendCommand("ls", "x-done");
        first.AppendComplete(0, "x-done");
        first.AppendCommand("tman gate", "x-open");
        await store.FlushAsync();

        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(store, "key", new TranscriptHeader { Command = "Local", DaemonInstanceId = "d-2" });
        var open = Assert.Single(second.Recovery!.Interrupted);
        Assert.Equal(("x-open", "tman gate"), open);
    }

    // ---- agent chats -----------------------------------------------------------------------------------------

    private static LedgerTerminal Chat(string kind, string sessionId, string state, string conversation) =>
        new(LedgerKinds.ChatId(kind, sessionId), state, kind, null) { Kind = kind, ConversationKey = LedgerKinds.Conversation(kind, conversation) };

    /// <summary>
    /// A chat that was mid-turn or waiting on the user is continued when its resume names the conversation; a chat
    /// that was done is resumed and left alone. Taken once either way.
    /// </summary>
    [Theory]
    [InlineData(LedgerKinds.Acp, ActivityClassifier.Working, true)]
    [InlineData(LedgerKinds.Acp, ActivityClassifier.NeedsInput, true)]
    [InlineData(LedgerKinds.Acp, ActivityClassifier.Idle, false)]
    public void AChat_IsContinuedOnlyWhenItWasUnfinished(string kind, string state, bool continued)
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Chat(kind, "chat-1", state, "conv-1")]);
        var next = Daemon("new");

        var verdict = next.Peek(LedgerKinds.ChatId(kind, "chat-1"))!;
        Assert.True(verdict.Restart);
        Assert.Equal(continued, verdict.Continue);

        var text = ChatContinuation.Take(next, kind, "conv-1");
        Assert.Equal(continued, text is not null);
        if (continued) Assert.Contains("Continue what you were doing", text);
        Assert.Null(ChatContinuation.Take(next, kind, "conv-1"));
        Assert.Null(next.Peek(LedgerKinds.ChatId(kind, "chat-1")));
    }

    /// <summary>Another conversation's resume takes nothing.</summary>
    [Fact]
    public void AResumeOfAnotherConversation_TakesNothing()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Chat(LedgerKinds.Acp, "chat-1", ActivityClassifier.Working, "conv-1")]);
        var next = Daemon("new");
        Assert.Null(ChatContinuation.Take(next, LedgerKinds.Acp, "conv-2"));
        Assert.Null(ChatContinuation.Take(next, "claude", "conv-1"));
        Assert.NotNull(next.Peek(LedgerKinds.ChatId(LedgerKinds.Acp, "chat-1")));
    }

    /// <summary>A pipes chat (/claude) is continued by its window: the spawn's reply carries the words; a terminal's never does.</summary>
    [Fact]
    public void APipesChat_IsToldWhatToSend_ATerminalIsTypedInto()
    {
        var working = new LedgerDecision("p-1", true, true, "agent-was-working", "old", ShutdownPlanner.ActionReplace) { Agent = "claude" };
        var idle = working with { Continue = false, Why = "agent-was-idle" };
        var wire = JsonSerializer.SerializeToElement(ProcessRpcHandler.ContinueFor(working, usePty: false));
        Assert.Contains("Continue what you were doing", wire.GetProperty("text").GetString());
        Assert.Null(ProcessRpcHandler.ContinueFor(working, usePty: true));
        Assert.Null(ProcessRpcHandler.ContinueFor(idle, usePty: false));
    }

    /// <summary>
    /// The user's auto-continue setting is a fact on the restart (<c>autoContinue: false</c>): the record is still taken
    /// (a claude in a shell is still resumed), but nothing is sent or typed to continue it. Absent or true changes nothing.
    /// </summary>
    [Fact]
    public void AutoContinueOff_WithholdsTheContinuation_NotTheResume()
    {
        var working = new LedgerDecision("p-1", true, true, "agent-was-working", "old", ShutdownPlanner.ActionReplace)
        { Agent = "claude", ShellResume = ["claude", "--resume", "s-1"] };

        var off = ProcessRpcHandler.WithholdWhenOff(working, autoContinueOff: true)!;
        Assert.False(off.Continue);
        Assert.True(off.Restart);
        Assert.Equal(working.ShellResume, off.ShellResume);
        Assert.Null(ProcessRpcHandler.ContinueFor(off, usePty: false));
        Assert.Same(working, ProcessRpcHandler.WithholdWhenOff(working, autoContinueOff: false));
        Assert.Null(ProcessRpcHandler.WithholdWhenOff(null, autoContinueOff: true));

        static BeagleTerm.Terminal.JsonRpcRequest Req(object p) => BeagleTerm.Terminal.JsonRpcProtocol.TryParseRequest(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "process.spawn", @params = p }))!;
        Assert.True(ProcessRpcHandler.AutoContinueOff(Req(new { autoContinue = false })));
        Assert.False(ProcessRpcHandler.AutoContinueOff(Req(new { autoContinue = true })));
        Assert.False(ProcessRpcHandler.AutoContinueOff(Req(new { command = "claude" })));
    }

    // ---- a Claude inside a shell -----------------------------------------------------------------------------

    private string Projects => Path.Combine(_dir, "projects");
    private string Work => Path.Combine(_dir, "work");

    private string Conversation(string cwd, string id, DateTime writtenUtc)
    {
        var dir = Path.Combine(Projects, ClaudeSessionDirectory.Encode(cwd));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, id + ".jsonl");
        File.WriteAllText(file, "{\"type\":\"user\"}\n");
        File.SetLastWriteTimeUtc(file, writtenUtc);
        return file;
    }

    private static AgentProcessDetector.ProcInfo P(int pid, int ppid, string name, params string[] args) => new(pid, ppid, name, args);

    /// <summary>A plain <c>claude</c> typed at a bash prompt: its conversation is the newest one of where it runs.</summary>
    [Fact]
    public void AClaudeInABash_IsResumedFromItsDirectorysNewestConversation()
    {
        const string old = "11111111-1111-1111-1111-111111111111", newest = "22222222-2222-2222-2222-222222222222";
        var now = DateTime.UtcNow;
        Conversation(Work, old, now.AddHours(-2));
        Conversation(Work, newest, now.AddMinutes(-1));
        var table = new[] { P(100, 1, "bash"), P(200, 100, "claude", "--model", "opus", "fix the bug") };

        var (argv, why) = ShellAgentResume.Find(100, table, Projects, pid => pid == 200 ? Work : null, now);
        Assert.Null(why);
        Assert.Equal(["claude", "--model", "opus", "--resume", newest], argv);
        Assert.Equal("claude --model opus --resume " + newest, ShellAgentResume.CommandLine(argv!, "/bin/bash"));
    }

    /// <summary>One started with <c>--resume &lt;id&gt;</c> names its conversation; no directory lookup is needed.</summary>
    [Fact]
    public void AClaudeThatNamedItsConversation_IsResumedThere()
    {
        const string id = "33333333-3333-3333-3333-333333333333";
        var table = new[] { P(100, 1, "zsh"), P(150, 100, "node", "/usr/lib/node_modules/.bin/claude", "--resume", id) };
        var (argv, why) = ShellAgentResume.Find(100, table, Projects, _ => null, DateTime.UtcNow);
        Assert.Null(why);
        Assert.Equal(["claude", "--resume", id], argv);
    }

    /// <summary>No conversation to find, or no Claude at all: the shell comes back as it is, and says why.</summary>
    [Fact]
    public void WithoutAConversation_TheShellStaysAShell()
    {
        var table = new[] { P(100, 1, "bash"), P(200, 100, "claude") };
        Assert.Equal((null, "no-conversation-found"),
            ShellAgentResume.Find(100, table, Projects, _ => Path.Combine(_dir, "empty"), DateTime.UtcNow));
        Assert.Equal((null, "no-claude-process"),
            ShellAgentResume.Find(100, [P(100, 1, "bash"), P(300, 100, "vim")], Projects, _ => "/x", DateTime.UtcNow));
    }

    /// <summary>
    /// agy typed at a bash prompt (the 2026-12-13 terminal: <c>agy --dangerously-skip-permissions -c</c>) used to come back
    /// as a bare shell after a restart — the shell resume knew only Claude. agy continues the newest conversation of its
    /// directory, so its flags plus <c>--continue</c> bring it back where it was.
    /// </summary>
    [Fact]
    public void AnAgyInABash_IsResumedWithContinue_KeepingItsFlags()
    {
        var table = new[] { P(100, 1, "bash"), P(200, 100, "agy", "--dangerously-skip-permissions", "-c"), P(300, 200, "slop-mcp", "serve") };
        var (argv, why) = ShellAgentResume.FindAgy(100, table);
        Assert.Null(why);
        Assert.Equal(["agy", "--dangerously-skip-permissions", "--continue"], argv);
        Assert.Equal("agy --dangerously-skip-permissions --continue", ShellAgentResume.CommandLine(argv!, "/bin/bash"));
    }

    [Theory]
    [InlineData(new[] { "--conversation", "abc", "--model", "m" }, new[] { "agy", "--model", "m", "--continue" })]
    [InlineData(new[] { "--conversation=abc" }, new[] { "agy", "--continue" })]
    [InlineData(new[] { "-r", "abc", "--sandbox" }, new[] { "agy", "--sandbox", "--continue" })]
    [InlineData(new[] { "-i", "fix the build", "--mode", "plan" }, new[] { "agy", "--mode", "plan", "--continue" })]
    [InlineData(new[] { "--continue" }, new[] { "agy", "--continue" })]
    public void AgysResumeArgv_DropsWhatNamedAConversationOrAPrompt(string[] args, string[] expected) =>
        Assert.Equal(expected, ShellAgentResume.AgyResumeArgv(args));

    [Fact]
    public void AnAgyOneShot_OrNoAgy_IsNotResumed()
    {
        Assert.Null(ShellAgentResume.AgyResumeArgv(["-p", "hi"]));
        Assert.Null(ShellAgentResume.AgyResumeArgv(["--print=hi"]));
        Assert.Equal((null, "not-resumable"), ShellAgentResume.FindAgy(100, [P(100, 1, "bash"), P(200, 100, "agy", "--prompt", "x")]));
        Assert.Equal((null, "no-agy-process"), ShellAgentResume.FindAgy(100, [P(100, 1, "bash"), P(200, 100, "claude")]));
    }

    /// <summary>The record carries the resume, and the next daemon's decision hands it to the restart that takes it.</summary>
    [Fact]
    public void TheShellResume_RidesTheLedgerToTheRestart()
    {
        IReadOnlyList<string> resume = ["claude", "--resume", "44444444-4444-4444-4444-444444444444"];
        Daemon("old").Record(ShutdownPlanner.ActionReplace,
        [
            new LedgerTerminal("p-bash", ActivityClassifier.Working, "claude", "bash") { ShellResume = resume },
            new LedgerTerminal("p-bash2", ActivityClassifier.Working, "claude", "bash") { ShellResumeWhy = "no-conversation-found" },
        ]);
        var next = Daemon("new");
        var taken = next.Take("p-bash")!;
        Assert.Equal(resume, taken.ShellResume);
        Assert.True(taken.Continue);
        var none = next.Take("p-bash2")!;
        Assert.Null(none.ShellResume);
        Assert.Equal("no-conversation-found", none.ShellResumeWhy);
    }

    /// <summary>The resume waits for the shell to draw its prompt and go quiet, and is never typed into a shell that ended.</summary>
    [Fact]
    public async Task TheResume_WaitsForTheShellsPrompt()
    {
        var screens = new Queue<string?>([null, "", "user@host:~$ "]);
        string? last = null;
        var quietReads = 0;
        var clock = new JumpingTimeProvider(); // the wait's own time: on a real clock a stalled machine used up the limit, with no quiet read
        var ready = await ShellAgentResume.WaitUntilReadyAsync(() =>
        {
            if (screens.Count > 0) last = screens.Dequeue();
            else quietReads++;
            return last;
        }, () => true, clock);
        Assert.True(ready);
        Assert.Empty(screens);
        Assert.True(quietReads >= 1);
        Assert.Equal(TimeSpan.FromMilliseconds(300) + ShellAgentResume.Quiet, clock.Elapsed); // two polls to the prompt, then the quiet

        Assert.False(await ShellAgentResume.WaitUntilReadyAsync(() => "$ ", () => false, new JumpingTimeProvider()));
    }

    /// <summary>
    /// A shell that never goes quiet, or draws nothing, is typed into once the wait is over: its terminal keeps the line until
    /// the shell reads it. Not one that ended meanwhile.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheResume_IsTypedAnywayOnceTheWaitIsOver(bool draws)
    {
        foreach (var lives in new[] { true, false })
        {
            var clock = new JumpingTimeProvider();
            var reads = 0;
            var ready = await ShellAgentResume.WaitUntilReadyAsync(() => draws ? $"loading {++reads}" : null,
                () => lives || clock.Elapsed < ShellAgentResume.ReadyWait, clock);
            Assert.Equal(lives, ready);
            Assert.Equal(TimeSpan.FromMilliseconds(10_050), clock.Elapsed); // the first look, one each 150 ms, past the ten seconds
        }
    }

    /// <summary>The line is quoted in the shell's own way only when a word needs it.</summary>
    [Fact]
    public void TheLine_IsQuotedForTheShell()
    {
        IReadOnlyList<string> argv = ["claude", "--append-system-prompt", "it's fine", "--resume", "id"];
        Assert.Equal("claude --append-system-prompt 'it'\\''s fine' --resume id", ShellAgentResume.CommandLine(argv, "bash"));
        Assert.Equal("claude --append-system-prompt 'it''s fine' --resume id", ShellAgentResume.CommandLine(argv, "pwsh"));
    }

    // ---- the switch --------------------------------------------------------------------------------------------

    /// <summary><c>BEAGLE_AUTO_RESTART=off</c>: no operation, command or chat comes back by itself.</summary>
    [Fact]
    public void SwitchedOff_NothingComesBackByItself()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace,
            [Operation("p-op", "tman gate"), Exec("x-1", "tman gate"), Chat(LedgerKinds.Acp, "c-1", ActivityClassifier.Working, "conv")]);
        var off = new ShutdownLedger(LedgerPath, "new") { AutoRestart = false, ExtraNoRerun = "" };
        Assert.All(OperationRelaunch.Plan(off.PendingRelaunches(), new HashSet<string>()), s => Assert.False(s.Relaunch));
        Assert.False(off.PeekExec("x-1")!.Restart);
        Assert.Null(off.TakeExec("x-1"));
        Assert.False(off.Peek(LedgerKinds.ChatId(LedgerKinds.Acp, "c-1"))!.Restart);
    }
}
