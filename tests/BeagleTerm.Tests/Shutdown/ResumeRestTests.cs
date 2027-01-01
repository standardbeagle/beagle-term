using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// What a server replace cut off beyond the terminals a window shows, under the one ledger and the one rule
/// (<see cref="ShutdownLedger"/>, <see cref="ComesBack"/>): an operation runs again only when its starter asked for it
/// (once, attempt counted, a waiter on the old id redirected), every other one is said to be cut off; an agent's
/// conversation is resumed, its command line never run; agent chats resume and continue only when they were unfinished; a
/// Claude inside a shell is resumed in the restarted shell.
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

    /// <summary>A start of the daemon's own that may have happened is not taken for one that failed: a failed one is made again.</summary>
    [Theory]
    [InlineData(PtyHostSpawnUnsureException.Reason, typeof(StartUnsureException))]
    [InlineData("not-found", typeof(InvalidOperationException))]
    public async Task TheDaemonsOwnStart_TellsUnsureFromFailed(string reason, Type expected)
    {
        await using var self = new DaemonSelfClient(null);
        var (request, reply) = self.Make("process.spawn", new { command = "x" });
        await self.Client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, "It may be running.", new { reason }, CancellationToken.None);
        Assert.Throws(expected, () => { reply(); });
    }

    private ShutdownLedger Daemon(string instance) => new(LedgerPath, instance) { AutoRestart = true, ExtraNoRerun = "" };

    private static JsonElement Spawn(object o) => JsonSerializer.SerializeToElement(o);

    private static LedgerTerminal Operation(string id, string line, bool once = false, int attempt = 1,
        IReadOnlyList<string>? prior = null, bool endsWithParent = false, bool rerun = true, string? agent = null) =>
        new(id, ActivityClassifier.Working, agent, line, once)
        {
            Rerun = rerun,
            KnownConversation = agent is not null,
            Relaunch = OperationRelaunch.SpecOf(Spawn(new { command = line.Split(' ')[0], args = line.Split(' ').Skip(1).ToArray(), launch = "operation", once, rerun })),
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

    private static readonly HashSet<string> NoDesktops = [];

    /// <summary>What a daemon does at its start: says what was cut off, then starts what comes back. Returns the spawns it made.</summary>
    private static async Task<List<JsonElement>> StartUp(ShutdownLedger ledger, OperationStore operations, IReadOnlySet<string>? shown,
        ResumeCommand? conversation = null, Func<JsonElement>? spawned = null, Func<LedgerDecision, bool>? mayRun = null)
    {
        var spawns = new List<JsonElement>();
        var steps = OperationRelaunch.Plan(ledger.PendingRelaunches(), shown, mayRun);
        OperationRelaunch.SayCutOff(ledger, steps, operations);
        await OperationRelaunch.RunAsync(ledger, steps, (method, p) =>
        {
            if (method == "sm.connect") return Task.FromResult(Spawn(new { sessionManagerId = "sm-cli" }));
            var spawn = Spawn(p);
            spawns.Add(spawn);
            if (spawned is not null) return Task.FromResult(spawned());
            // The real spawn takes the record it continues (process.spawn {continueOf}).
            var cut = ledger.Take(spawn.GetProperty("continueOf").GetString()!)!;
            operations.Redirect([.. cut.PriorOperationIds, OperationStore.IdForProcess(cut.ProcessId)],
                operations.Begin("process", "p-new", "sm-cli", "npm").Id, cut.NextAttempt);
            return Task.FromResult(Spawn(new { processId = "p-new" }));
        }, _ => Task.FromResult(conversation), operations, CancellationToken.None);
        return spawns;
    }

    /// <summary>
    /// An operation whose starter asked for it, and that no desktop shows, is run again once by the next daemon, through its
    /// own spawn naming the cut-off run. A daemon after that finds nothing to start.
    /// </summary>
    [Fact]
    public async Task AnOperationThatAskedForIt_RunsAgainOnce()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "npm run dev")]);
        var next = Daemon("new");
        var operations = new OperationStore();

        var spawn = Assert.Single(await StartUp(next, operations, NoDesktops));
        Assert.Equal("npm", spawn.GetProperty("command").GetString());
        Assert.Equal("run", spawn.GetProperty("args")[0].GetString());
        Assert.Equal("sm-cli", spawn.GetProperty("sessionManagerId").GetString());
        Assert.Equal("p-op", spawn.GetProperty("continueOf").GetString());
        Assert.True(spawn.GetProperty("rerun").GetBoolean()); // and after the next stop too
        Assert.Equal(("op-p-new", OperationStore.States.Running), (operations.Get("op-p-op")!.Id, operations.Get("op-p-op")!.State));

        Assert.Empty(await StartUp(next, operations, NoDesktops));
        Assert.Empty(Daemon("third").PendingRelaunches());
    }

    /// <summary>
    /// A command nobody asked to run again never does. Its operation says so: cut off, with no exit code, no result of the
    /// program and no alert, and what to do. Whoever waited for it hears it once, at the first start after the stop.
    /// </summary>
    [Fact]
    public async Task ACommand_IsCutOff_AndNeverRunsAgain()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "./release.sh", rerun: false, attempt: 2, prior: ["op-p-1"])]);
        var next = Daemon("new");
        var operations = new OperationStore();
        var finished = new List<OperationStore.Operation>();
        operations.Finished += finished.Add;

        Assert.Empty(await StartUp(next, operations, NoDesktops));

        var op = operations.Get("op-p-op")!;
        Assert.Same(op, Assert.Single(finished));
        Assert.Same(op, operations.Get("op-p-1")); // an id from the run before finds it too
        Assert.True(await operations.WaitAsync(op, TestTimeouts.Hang, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        Assert.Equal(OperationStore.States.CutOff, op.State);
        Assert.Null(op.ExitCode);
        Assert.Equal(("./release.sh", "not-run-again", ShutdownPlanner.ActionReplace), (op.Command, op.Cut!.Why, op.Cut.Action));
        Assert.Contains("was not run again", op.Cut.Note);
        Assert.Equal((RunOutcome.Unknown, "cut-off-not-run-again"), (op.Outcome!.Outcome, op.Outcome.Cause));
        Assert.False(op.Outcome.Alerts);
        var wire = JsonSerializer.SerializeToElement(OperationRpcHandler.Project(op, null));
        Assert.Equal("cut-off", wire.GetProperty("state").GetString());
        Assert.Equal("not-run-again", wire.GetProperty("cutOff").GetProperty("why").GetString());
        Assert.Equal(op.Cut.Note, wire.GetProperty("note").GetString());
        Assert.Empty(next.PendingRelaunches());
    }

    /// <summary>One a desktop shows keeps its record, so its window can offer "Run again"; pressed, the old id answers with that run.</summary>
    [Fact]
    public async Task ACommandADesktopShows_KeepsItsRecord_AndIsAnnouncedOnce()
    {
        Daemon("old").Record(ShutdownPlanner.ActionStop, [Operation("p-op", "tman gate", rerun: false)]);
        var shown = new HashSet<string> { "p-op" };
        var next = Daemon("new");
        var operations = new OperationStore();
        Assert.Empty(await StartUp(next, operations, shown));
        Assert.Equal(OperationStore.States.CutOff, operations.Get("op-p-op")!.State);
        Assert.False(next.Peek("p-op")!.Restart);

        // A server after that one still answers for it, and announces nothing.
        var later = new OperationStore();
        var finished = 0;
        later.Finished += _ => finished++;
        Assert.Empty(await StartUp(Daemon("third"), later, shown));
        Assert.Equal(OperationStore.States.CutOff, later.Get("op-p-op")!.State);
        Assert.Equal(0, finished);

        var again = later.Begin("process", "p-new", "sm-1", "tman");
        later.Redirect(["op-p-op"], again.Id, attempt: 2);
        Assert.Same(again, later.Get("op-p-op"));
    }

    /// <summary>An agent's operation resumes its conversation. Its own command line, which holds the first prompt, is not run.</summary>
    [Fact]
    public async Task AnAgentsOperation_ResumesItsConversation_AndNotItsCommand()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "claude -p publish-it", rerun: false, agent: "claude")]);
        var resume = new ResumeCommand(["claude", "--resume", "conv-1"], "/work");
        var spawn = Assert.Single(await StartUp(Daemon("new"), new OperationStore(), NoDesktops, resume));
        Assert.Equal("claude", spawn.GetProperty("command").GetString());
        Assert.Equal(["--resume", "conv-1"], spawn.GetProperty("args").EnumerateArray().Select(a => a.GetString()!));
        Assert.Equal("/work", spawn.GetProperty("cwd").GetString());
        Assert.DoesNotContain("publish-it", spawn.GetRawText());
    }

    [Fact]
    public async Task AnAgentWhoseConversationIsGone_IsCutOff_NotStartedOver()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "claude -p publish-it", rerun: false, agent: "claude")]);
        var next = Daemon("new");
        var operations = new OperationStore();
        Assert.Empty(await StartUp(next, operations, NoDesktops));
        Assert.Equal("conversation-unknown", operations.Get("op-p-op")!.Cut!.Why);
        Assert.Empty(next.PendingRelaunches());
    }

    /// <summary>A start that failed, or that nobody can say happened, is not tried again by the daemons after this one, and says which it was.</summary>
    [Theory]
    [InlineData(true, OperationRelaunch.StartUnsure, "cut-off-restart-unsure", "could not tell whether it started")]
    [InlineData(false, OperationRelaunch.StartFailed, "cut-off-not-run-again", "could not be started")]
    public async Task AStartThatWentWrong_IsSaid_AndNotTriedAgain(bool unsure, string why, string cause, string words)
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "npm run dev")]);
        var next = Daemon("new");
        var operations = new OperationStore();
        await StartUp(next, operations, NoDesktops, spawned: () => throw (unsure ? new StartUnsureException("x") : new InvalidOperationException("x")));
        var op = operations.Get("op-p-op")!;
        Assert.Equal((why, cause), (op.Cut!.Why, op.Outcome!.Cause));
        Assert.Contains(words, op.Cut.Note);
        Assert.Empty(next.PendingRelaunches());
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

    /// <summary>Asked for or not: <c>op start --once</c>, a deploy, and an operation ending with its (gone) parent never run again.</summary>
    [Theory]
    [InlineData("tman gate", true, false, "run-once")]
    [InlineData("tman push-win", false, false, "not-rerunnable")]
    [InlineData("tman gate", false, true, "ends-with-parent")]
    public async Task OnceDeploysAndChildren_DoNotRunAgain_EvenWhenAsked(string line, bool once, bool endsWithParent, string why)
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", line, once, endsWithParent: endsWithParent)]);
        var next = Daemon("new");
        var operations = new OperationStore();
        Assert.Empty(await StartUp(next, operations, NoDesktops));
        Assert.Equal(why, operations.Get("op-p-op")!.Cut!.Why);
        Assert.Empty(next.PendingRelaunches());
    }

    /// <summary>One a desktop shows is the window's to start again, and the record stays for its verdict: never both.</summary>
    [Fact]
    public async Task AnOperationShownOnADesktop_IsLeftToTheWindow()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "npm run dev")]);
        var next = Daemon("new");
        var operations = new OperationStore();
        Assert.Empty(await StartUp(next, operations, new HashSet<string> { "p-op" }));
        // It is on its way back: whoever asks waits for it, instead of hearing that nobody knows it.
        var pending = operations.Get("op-p-op")!;
        Assert.Equal((OperationStore.States.Pending, false), (pending.State, pending.IsDone));
        Assert.True(next.Peek("p-op")!.Restart);

        var waiting = operations.WaitForEndAsync(pending, TestTimeouts.Hang, CancellationToken.None);
        var again = operations.Begin("process", "p-new", "sm-1", "npm");
        operations.Redirect(["op-p-op"], again.Id, attempt: 2);
        Assert.False(waiting.IsCompleted);
        operations.Complete("p-new", 0, "ok");
        Assert.Same(again, await waiting.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>No window came for it: whoever waits is told, once, and the window that opens later still finds the record.</summary>
    [Fact]
    public async Task AnOperationNoWindowCameFor_IsSaidToBeCutOff()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "npm run dev")]);
        var next = Daemon("new");
        var operations = new OperationStore();
        var shown = new HashSet<string> { "p-op" };
        await StartUp(next, operations, shown);
        var waiting = operations.WaitForEndAsync(operations.Get("op-p-op")!, TestTimeouts.Hang, CancellationToken.None);

        OperationRelaunch.GiveUp(next, OperationRelaunch.Plan(next.PendingRelaunches(), shown), operations, _ => false);
        var op = await waiting.WaitAsync(TestTimeouts.Hang);
        Assert.Equal((OperationStore.States.CutOff, OperationRelaunch.NoWindow), (op.State, op.Cut!.Why));
        Assert.True(next.Peek("p-op")!.Restart);

        // The server after this one doesn't promise it again either.
        var later = new OperationStore();
        await StartUp(Daemon("third"), later, shown);
        Assert.Equal(OperationStore.States.CutOff, later.Get("op-p-op")!.State);
    }

    /// <summary>
    /// A terminal that may still run in its host is neither started a second time nor said to be cut off. It is settled once
    /// that is known: gone, or taken over as itself.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOperationThatMayStillRun_IsNotStartedBesideItself(bool ranOn)
    {
        Daemon("old").Record(ShutdownPlanner.ActionStop, [Operation("p-op", "npm run dev"), Operation("p-build", "make", rerun: false)]);
        var next = Daemon("new");
        var operations = new OperationStore();
        Assert.Empty(await StartUp(next, operations, NoDesktops, mayRun: _ => true));
        Assert.All(["op-p-op", "op-p-build"], id => Assert.Equal(OperationStore.States.Pending, operations.Get(id)!.State));

        if (ranOn)
        {
            var waiting = operations.WaitForEndAsync(operations.Get("op-p-build")!, TestTimeouts.Hang, CancellationToken.None);
            var same = operations.Begin("process", "p-build", "sm-1", "make");
            operations.Begin("process", "p-op", "sm-1", "npm");
            foreach (var id in new[] { "p-build", "p-op" }) next.DropTakenOver(id);
            Assert.Equal(OperationStore.States.Running, operations.Get("op-p-build")!.State);
            // Both end before anybody looks again: they ended by themselves, so neither starts a second time.
            operations.Complete("p-build", 0, "ok");
            operations.Complete("p-op", 1, "no");
            Assert.Empty(await StartUp(next, operations, NoDesktops));
            Assert.Equal(OperationStore.States.Exited, operations.Get("op-p-op")!.State);
            Assert.Same(same, await waiting.WaitAsync(TestTimeouts.Hang));
            return;
        }
        Assert.Single(await StartUp(next, operations, NoDesktops));
        Assert.Equal("op-p-new", operations.Get("op-p-op")!.Id);
        Assert.Equal("not-run-again", operations.Get("op-p-build")!.Cut!.Why);
    }

    /// <summary>
    /// Nobody waits for good. When the time is up, an operation that nothing is about to bring back is said to be cut off,
    /// whatever held it up, and no later server starts it unseen. One known to run is waited for.
    /// </summary>
    [Theory]
    [InlineData("tile-closed", "not-run-again")]
    [InlineData("nobody-could-look", "not-reached")]
    [InlineData("runs", null)]
    [InlineData("record-gone", "not-run-again")]
    public async Task AWait_IsOver_WhenNothingIsAboutToBringItBack(string held, string? why)
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "npm run dev")]);
        var next = Daemon("new");
        var operations = new OperationStore();
        var mayRun = held is "nobody-could-look" or "runs";
        await StartUp(next, operations, new HashSet<string> { "p-op" }, mayRun: _ => mayRun);
        Assert.Equal(OperationStore.States.Pending, operations.Get("op-p-op")!.State);
        if (held == "record-gone") next.Take("p-op");

        var gone = OperationRelaunch.GiveUp(next, OperationRelaunch.Plan(next.PendingRelaunches(), NoDesktops, _ => mayRun), operations, _ => held == "runs");
        Assert.Equal(held == "record-gone" ? ["p-op"] : Array.Empty<string>(), gone);
        foreach (var id in gone) OperationRelaunch.SayForgotten(operations, id, DateTimeOffset.UtcNow);

        var op = operations.Get("op-p-op")!;
        Assert.Equal((why is null ? OperationStore.States.Pending : OperationStore.States.CutOff, why), (op.State, op.Cut?.Why));
        if (why is not null) Assert.Empty(await StartUp(Daemon("third"), new OperationStore(), NoDesktops));
    }

    /// <summary>A server that read the records before the new run took its own doesn't bring the old id back after it.</summary>
    [Fact]
    public void AnIdThatAnswersWithTheNewRun_KeepsDoingSo()
    {
        var operations = new OperationStore();
        operations.Await("p-op", "npm", null, DateTimeOffset.UtcNow, "x");
        var again = operations.Begin("process", "p-new", "sm-1", "npm");
        operations.Redirect(["op-p-op"], again.Id, attempt: 2);

        operations.Await("p-op", "npm", null, DateTimeOffset.UtcNow, "x");
        operations.CutOff("p-op", "npm", null, new OperationStore.Cut("stop", "not-run-again", DateTimeOffset.UtcNow, "x"));
        Assert.Same(again, operations.Get("op-p-op"));
    }

    /// <summary>A start too large to keep cannot be repeated, and whoever waits is still told.</summary>
    [Fact]
    public async Task AnOperationWithAHugeStart_IsSaidToBeCutOff()
    {
        var huge = Operation("p-op", "npm run dev") with
        { Relaunch = Spawn(new { command = "npm", args = new[] { new string('x', 70_000) }, launch = "operation" }) };
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [huge]);
        var operations = new OperationStore();
        Assert.Empty(await StartUp(Daemon("new"), operations, NoDesktops));
        var op = operations.Get("op-p-op")!;
        Assert.Equal(("npm", ShutdownLedger.TooLargeReason), (op.Command, op.Cut!.Why));
    }

    /// <summary>What the first start asked for is on the record for a run the user starts, too: never by itself, and who hears of its end.</summary>
    [Fact]
    public void TheRecord_KeepsWhatTheStartAskedFor()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace,
            [Operation("p-op", "npm run dev", once: true, endsWithParent: true) with { ReportTo = "p-parent" }]);
        var d = Daemon("new").Take("p-op")!;
        Assert.Equal((true, true, "p-parent"), (d.RunOnce, d.EndsWithParent, d.ReportTo));
    }

    /// <summary>The desktops cannot be read: a window may be about to start it, so the daemon does not.</summary>
    [Fact]
    public async Task WithTheDesktopsUnread_TheDaemonStartsNothing()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Operation("p-op", "npm run dev")]);
        var next = Daemon("new");
        var operations = new OperationStore();
        Assert.Empty(await StartUp(next, operations, null));
        Assert.Equal(OperationStore.States.CutOff, operations.Get("op-p-op")!.State);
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

    /// <summary>The next daemon's seed names the commands still open at the cut: they are shown as cut off, never run again.</summary>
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
        new(LedgerKinds.ChatId(kind, sessionId), state, kind, null) { Kind = kind, Resumable = true, ConversationKey = LedgerKinds.Conversation(kind, conversation) };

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

    /// <summary>
    /// The conversation its hook reported is the one resumed, its own flags kept: not the newest file of the directory
    /// (another Claude writes there too), and not the one its command line names (a <c>/clear</c> has left that one).
    /// </summary>
    [Fact]
    public void AClaudeInABash_IsResumedByTheConversationItsHookReported()
    {
        const string old = "11111111-1111-1111-1111-111111111111", newest = "22222222-2222-2222-2222-222222222222",
            hooked = "66666666-6666-6666-6666-666666666666";
        var now = DateTime.UtcNow;
        Conversation(Work, newest, now.AddMinutes(-1));
        IReadOnlyList<string>? Resume(params string[] args) => ShellAgentResume.Find(100,
            [P(100, 1, "bash"), P(200, 100, "claude", args)], Projects, _ => Work, now, reported: (200, ["claude", "--resume", hooked])).Argv;
        Assert.Equal(["claude", "--model", "opus", "--resume", hooked], Resume("--model", "opus", "fix the bug"));
        Assert.Equal(["claude", "--resume", hooked], Resume("--resume", old));
    }

    /// <summary>
    /// Two Claudes under one shell (the first stopped with Ctrl+Z): the one that reported comes back with its own flags,
    /// never with the other's leave to skip permissions. A report of a process that has gone names no other one's.
    /// </summary>
    [Fact]
    public void AReport_CountsOnlyForTheClaudeThatMadeIt()
    {
        const string first = "11111111-1111-1111-1111-111111111111", second = "66666666-6666-6666-6666-666666666666";
        var table = new[] { P(100, 1, "bash"), P(200, 100, "claude", "--dangerously-skip-permissions", "--resume", first), P(300, 100, "claude") };
        IReadOnlyList<string>? Resume(int reporter) => ShellAgentResume.Find(100, table, Projects, _ => Work, DateTime.UtcNow,
            reported: (reporter, ["claude", "--resume", second])).Argv;
        Assert.Equal(["claude", "--resume", second], Resume(300));
        Assert.Equal(["claude", "--dangerously-skip-permissions", "--resume", first], Resume(999));
    }

    /// <summary>
    /// Two Claudes in one directory, neither naming its conversation: the newest file may be the other one's, and
    /// resuming it would tell the wrong conversation to continue. One in another directory changes nothing.
    /// </summary>
    [Fact]
    public void WithAnotherClaudeInTheDirectory_TheConversationIsNotGuessed()
    {
        const string newest = "22222222-2222-2222-2222-222222222222";
        var now = DateTime.UtcNow;
        Conversation(Work, newest, now.AddMinutes(-1));
        var table = new[] { P(100, 1, "bash"), P(200, 100, "claude"), P(300, 1, "pwsh"), P(400, 300, "node", "/opt/claude") };
        Assert.Equal((null, "another-claude-here"), ShellAgentResume.Find(100, table, Projects, _ => Work, now));
        Assert.Equal(["claude", "--resume", newest],
            ShellAgentResume.Find(100, table, Projects, pid => pid == 400 ? Path.Combine(_dir, "other") : Work, now).Argv);
        // Where it runs cannot be read: it may be here.
        Assert.Equal((null, "another-claude-here"), ShellAgentResume.Find(100, table, Projects, pid => pid == 400 ? null : Work, now));
        // Its launcher and what it launched are the same Claude.
        Assert.Equal(["claude", "--resume", newest], ShellAgentResume.Find(100,
            [P(100, 1, "bash"), P(200, 100, "claude"), P(201, 200, "node", "/opt/claude")], Projects, _ => Work, now).Argv);
    }

    /// <summary>A copy (<c>--fork-session</c>) is resumed as itself, not as the conversation it was made from.</summary>
    [Fact]
    public void AForkedClaude_IsResumedAsItself()
    {
        const string source = "44444444-4444-4444-4444-444444444444", copy = "55555555-5555-5555-5555-555555555555";
        var now = DateTime.UtcNow;
        Conversation(Work, source, now.AddHours(-2));
        Conversation(Work, copy, now.AddMinutes(-1));
        IReadOnlyList<string>? Resume(params string[] args) => ShellAgentResume.Find(100,
            [P(100, 1, "bash"), P(200, 100, "claude", args)], Projects, _ => Work, now).Argv;
        Assert.Equal(["claude", "--resume", copy], Resume("--resume", source, "--fork-session", "--session-id", copy));
        Assert.Equal(["claude", "--resume", copy], Resume("--resume", source, "--fork-session"));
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

    /// <summary>The line is quoted in the shell's own way only when a word needs it.</summary>
    [Fact]
    public void TheLine_IsQuotedForTheShell()
    {
        IReadOnlyList<string> argv = ["claude", "--append-system-prompt", "it's fine", "--resume", "id"];
        Assert.Equal("claude --append-system-prompt 'it'\\''s fine' --resume id", ShellAgentResume.CommandLine(argv, "bash"));
        Assert.Equal("claude --append-system-prompt 'it''s fine' --resume id", ShellAgentResume.CommandLine(argv, "pwsh"));
    }

    // ---- the switch --------------------------------------------------------------------------------------------

    /// <summary><c>BEAGLE_AUTO_RESTART=off</c>: no operation or chat comes back by itself, asked for or not.</summary>
    [Fact]
    public void SwitchedOff_NothingComesBackByItself()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace,
            [Operation("p-op", "tman gate"), Chat(LedgerKinds.Acp, "c-1", ActivityClassifier.Working, "conv")]);
        var off = new ShutdownLedger(LedgerPath, "new") { AutoRestart = false, ExtraNoRerun = "" };
        Assert.All(OperationRelaunch.Plan(off.PendingRelaunches(), NoDesktops), s => Assert.Equal((false, "auto-restart-off"), (s.Back, s.Why)));
        Assert.False(off.Peek(LedgerKinds.ChatId(LedgerKinds.Acp, "c-1"))!.Restart);
    }
}
