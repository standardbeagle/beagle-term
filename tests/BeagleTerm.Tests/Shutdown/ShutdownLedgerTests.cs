using System.Collections.Concurrent;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Outcome = BeagleTerm.SessionServer.AutoContinue.Outcome;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// <see cref="ShutdownLedger"/>: what a stop or replace cut off, recorded by the daemon that goes (state at the
/// announcement) and decided on by the daemon that comes next — what comes back by itself is <see cref="ComesBack"/>'s
/// rule, and an agent is told to continue unless it was idle — taken once by the restart that names it.
/// </summary>
public sealed class ShutdownLedgerTests : IDisposable
{
    private readonly TestTempDir _dirTemp = TestTempDir.Create("ledger-tests");
    private string _dir => _dirTemp.Path;
    private string PathOf => Path.Combine(_dir, ShutdownLedger.FileName);

    public void Dispose()
    {
        _dirTemp.Dispose();
    }

    private ShutdownLedger Daemon(string instance, TimeProvider? time = null) =>
        new(PathOf, instance, time) { AutoRestart = true, ExtraNoRerun = "" };

    private static LedgerTerminal Agent(string id, string state) => new(id, state, "claude", "claude --model opus") { KnownConversation = true };
    private static LedgerTerminal Command(string id, string line, bool once = false, bool rerun = false) =>
        new(id, ActivityClassifier.Working, null, line, once) { Rerun = rerun };

    [Fact]
    public void TheRecord_SurvivesTheReplace_AndIsTakenExactlyOnce()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Agent("p-1", ActivityClassifier.Working)]);
        Assert.True(File.Exists(PathOf));

        // A new process: the daemon that comes next reads the file the old one wrote.
        var next = Daemon("new");
        var peek = next.Peek("p-1");
        Assert.NotNull(peek);
        Assert.True(peek!.Restart);
        Assert.True(peek.Continue);
        Assert.Equal("old", peek.Cut);
        Assert.Equal(ShutdownPlanner.ActionReplace, peek.Action);

        var taken = next.Take("p-1");
        Assert.NotNull(taken);
        Assert.Null(next.Take("p-1"));
        Assert.Null(next.Peek("p-1"));
        // Consumed: the file goes with its last record, and a third daemon finds nothing.
        Assert.False(File.Exists(PathOf));
        Assert.Null(Daemon("third").Peek("p-1"));
    }

    [Fact]
    public void ADaemon_NeverActsOnItsOwnRecords()
    {
        var self = Daemon("old");
        self.Record(ShutdownPlanner.ActionReplace, [Agent("p-1", ActivityClassifier.Working)]);
        Assert.Null(self.Peek("p-1"));
        Assert.Null(self.Take("p-1"));
    }

    [Theory]
    [InlineData(ActivityClassifier.Working, true, "agent-was-working")]
    [InlineData(ActivityClassifier.NeedsInput, true, "agent-was-waiting")]
    [InlineData(ActivityClassifier.Unknown, true, "agent-state-unknown")]
    [InlineData(ActivityClassifier.Idle, false, "agent-was-idle")]
    public void AnAgent_IsContinuedUnlessItWasIdleAtTheAnnouncement(string state, bool continues, string why)
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Agent("p-1", state)]);
        var d = Daemon("new").Peek("p-1")!;
        // Every agent comes back (it resumes its conversation); only one that was in the middle of work is told to go on.
        Assert.True(d.Restart);
        Assert.Equal(continues, d.Continue);
        Assert.Equal(why, d.Why);
    }

    [Fact]
    public void TheStateIsTheOneAtTheAnnouncement_NotAfterTheNoteMadeTheAgentPark()
    {
        var old = Daemon("old");
        old.Record(ShutdownPlanner.ActionReplace, [Agent("p-1", ActivityClassifier.Working)]);
        // The agent parks and goes idle; a later record (a late tick, the final stop) does not overwrite it.
        old.Record(ShutdownPlanner.ActionReplace, [Agent("p-1", ActivityClassifier.Idle)]);
        Assert.True(Daemon("new").Peek("p-1")!.Continue);
    }

    /// <summary>The one rule: what comes back by itself after a stop, and as what.</summary>
    [Theory]
    [InlineData("pwsh", null, false, false, true, "shell")]
    [InlineData("./release.sh", null, false, false, false, "none")]
    [InlineData("npm run dev", null, true, false, false, "asked")]
    [InlineData("claude -p publish-it", "claude", false, true, false, "conversation")]
    [InlineData("claude -p publish-it", "claude", false, false, false, "none")]
    [InlineData("claude -p publish-it", "claude", true, true, false, "conversation")] // resumed: its first prompt is not sent again
    public void OnlyShellsConversationsAndWhatWasAskedFor_ComeBack(string line, string? agent, bool rerun, bool conversation, bool shell, string back)
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace,
            [new LedgerTerminal("p-1", ActivityClassifier.Unknown, agent, line) { Rerun = rerun, KnownConversation = conversation, PlainShell = shell }]);
        var next = Daemon("new");
        var d = next.Peek("p-1")!;
        Assert.Equal((back, back != "none"), (d.Back, d.Restart));
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(d.Wire());
        Assert.Equal((back, back != "none"), (wire.GetProperty("back").GetString(), wire.GetProperty("restart").GetBoolean()));
        if (agent is null) Assert.False(d.Continue);
        // "Run again" at a press still finds the record.
        Assert.NotNull(next.Take("p-1"));
    }

    /// <summary>A record the server before this rule wrote says nothing of shells or wishes: only an agent is brought back from one.</summary>
    [Theory]
    [InlineData("\"Agent\":\"claude\"", true)]
    [InlineData("\"Agent\":null", false)]
    [InlineData("\"Agent\":null,\"ShellResume\":[\"claude\",\"--resume\",\"c-1\"]", false)] // an agent ran in it: a script can start one too
    public void ARecordFromAnOlderServer_StartsNoCommand(string agent, bool back)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(PathOf, $$$"""{"p-1":{"Cut":"old","Action":"replace","State":"working",{{{agent}}},"RecordedAt":"{{{DateTimeOffset.UtcNow:O}}}"}}""");
        Assert.Equal(back, Daemon("new").Peek("p-1")!.Restart);
    }

    [Fact]
    public void RecordsNothingTook_AreReportedWithTheirReason_AndKept()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace,
            [Agent("p-1", ActivityClassifier.Working), Command("p-2", "git push origin main"), Agent("p-3", ActivityClassifier.Idle)]);
        var next = Daemon("new");
        next.Take("p-3");
        Assert.Equal(2, next.ReportUntaken());
        // Reported, not dropped: a window that opens later may still restart them.
        Assert.NotNull(next.Peek("p-1"));
        Assert.NotNull(next.Peek("p-2"));
    }

    [Theory]
    [InlineData("git push origin main")]
    [InlineData("fleet-run --cores 8 -- tman push-win")]
    [InlineData("gh pr merge 85 --squash")]
    [InlineData("tman run --name x -- npm publish")]
    [InlineData("git -C ../repo push")]
    [InlineData("git --no-pager push origin")]
    [InlineData("gh -R o/r pr merge 85")]
    [InlineData("kubectl --context prod apply -f x.yaml")]
    [InlineData("terraform apply")]
    [InlineData("yarn npm publish")]
    [InlineData("npm run deploy")]
    [InlineData("./deploy.sh prod")]
    [InlineData("bash scripts/publish-windows.sh")]
    public void ADeployOrPush_IsNotReRun_EvenWhenAsked(string line)
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Command("p-1", line, rerun: true)]);
        var d = Daemon("new").Peek("p-1")!;
        Assert.False(d.Restart);
        Assert.Equal("not-rerunnable", d.Why);
    }

    [Theory]
    [InlineData("tman gate")]
    [InlineData("git status")]
    [InlineData("git pushd-helper")]
    [InlineData("pnpm vitest")]
    [InlineData("git log -- push")]
    [InlineData("dotnet test --filter Redeploys")]
    public void TestsBuildsAndLookalikes_MayBeAskedFor(string line) =>
        Assert.Null(RerunPolicy.NotRerunnable(line, extra: ""));

    [Fact]
    public void ExtraPatterns_AndRunOnce_AreNotReRun()
    {
        Assert.Equal("make deploy", RerunPolicy.NotRerunnable("make deploy PROD=1", extra: "make deploy; kubectl apply"));
        Daemon("old").Record(ShutdownPlanner.ActionStop, [Command("p-1", "./migrate.sh", once: true, rerun: true)]);
        var d = Daemon("new").Peek("p-1")!;
        Assert.False(d.Restart);
        Assert.Equal("run-once", d.Why);
    }

    /// <summary>
    /// A line held for a terminal (another agent's resume, offered behind what runs there) does not make that terminal a
    /// shell: a command that holds one is still a command, at a crash and at a stop.
    /// </summary>
    [Theory]
    [InlineData(false, "none")]
    [InlineData(true, "shell")]
    public void AHeldLine_DoesNotMakeACommandAShell(bool shell, string back)
    {
        string[] line = ["claude", "--resume", "c-1"];
        var cut = new LedgerDecision("p-0", true, false, "x", "older", ShutdownPlanner.ActionStop) { ShellResume = line };
        var crashed = Daemon("old");
        crashed.Hold("p-1", new HeldShellResume(cut, line), shell);
        Assert.Equal(back, Daemon("new").Peek("p-1")!.Back);

        crashed.Record(ShutdownPlanner.ActionStop, [new LedgerTerminal("p-1", ActivityClassifier.Working, null, "x") { PlainShell = shell }]);
        Assert.Equal(back, Daemon("new").Peek("p-1")!.Back);
    }

    /// <summary>The same when the next run of a cut-off terminal takes its record and holds the line.</summary>
    [Theory]
    [InlineData(false, "none")]
    [InlineData(true, "shell")]
    public void ATakenLine_IsHeldForWhatRunsNow(bool shell, string back)
    {
        Daemon("old").Record(ShutdownPlanner.ActionStop,
            [new LedgerTerminal("p-1", ActivityClassifier.Working, "claude", "x") { PlainShell = shell, ShellResume = ["claude", "--resume", "c-1"] }]);
        Assert.NotNull(Daemon("new").Take("p-1", heldBy: "p-2", heldByShell: shell));
        Assert.Equal(back, Daemon("third").Peek("p-2")!.Back);
    }

    /// <summary>A server that died after it wrote its records may have ended nothing: what runs on is not cut off.</summary>
    [Fact]
    public void WhatStillRuns_LosesItsRecord()
    {
        Daemon("old").Record(ShutdownPlanner.ActionStop, [Command("p-1", "npm run dev", rerun: true), Command("p-2", "npm run dev", rerun: true)]);
        var next = Daemon("new");
        next.DropTakenOver("p-1");
        next.DropTakenOver("p-unknown");
        Assert.Null(next.Peek("p-1"));
        Assert.True(next.Peek("p-2")!.Restart);
    }

    /// <summary>A window is not told to start one that may still run where this server does not hold it.</summary>
    [Fact]
    public void AWindow_StartsNothingThatMayStillRun()
    {
        Daemon("old").Record(ShutdownPlanner.ActionStop, [Command("p-1", "npm run dev", rerun: true), Command("p-2", "npm run dev", rerun: true)]);
        var next = Daemon("new");
        next.MayStillRun = () => d => d.ProcessId == "p-1";
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(next.Wire(["p-1", "p-2"]));
        Assert.False(wire.GetProperty("p-1").GetProperty("restart").GetBoolean());
        Assert.True(wire.GetProperty("p-2").GetProperty("restart").GetBoolean());
        Assert.NotNull(next.Peek("p-1")); // the user can still press Run again
    }

    /// <summary>
    /// The server before this one ends its chats on its way out, so a window that asks earlier waits for that instead of
    /// hearing that nothing comes back, which it takes as the last word.
    /// </summary>
    [Fact]
    public async Task AWindow_IsAnsweredOnceTheServerThatCutItOffIsGone()
    {
        Daemon("old").Record(ShutdownPlanner.ActionStop, [Command("p-1", "npm run dev", rerun: true)]);
        var next = Daemon("new");
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        next.MayStillRun = () => { var runs = !exited.Task.IsCompleted; return d => d.Cut == "old" && runs; };
        next.WhenGone = (cut, ct) => cut == "old" ? exited.Task.WaitAsync(ct) : Task.CompletedTask;
        await next.WhenGoneAsync(["p-unknown"], CancellationToken.None).WaitAsync(TestTimeouts.Hang); // nothing to wait for

        var asked = next.WhenGoneAsync(["p-1"], CancellationToken.None);
        Assert.False(asked.IsCompleted);
        Assert.False(Restarts());
        exited.SetResult();
        await asked.WaitAsync(TestTimeouts.Hang);
        Assert.True(Restarts());

        bool Restarts() => System.Text.Json.JsonSerializer.SerializeToElement(next.Wire(["p-1"])).GetProperty("p-1").GetProperty("restart").GetBoolean();
    }

    /// <summary>
    /// Who may go on as a cut-off terminal: a window, the server itself, or the very same command. Another program would
    /// otherwise answer for an operation somebody waits for.
    /// </summary>
    [Fact]
    public void ARecord_IsForAWindowOrTheSameCommand()
    {
        Daemon("old").Record(ShutdownPlanner.ActionStop, [Command("p-1", "npm run dev") with { StartedAs = TileStarts.DigestOf("npm", ["run", "dev"]) }, Command("p-2", "x")]);
        var next = Daemon("new");
        var d = next.Peek("p-1")!;
        Assert.True(d.MayBeTakenBy(false, "npm", ["run", "dev"]));
        Assert.False(d.MayBeTakenBy(false, "curl", ["example.test"]));
        Assert.True(d.MayBeTakenBy(true, "curl", ["example.test"]));
        Assert.False(next.Peek("p-2")!.MayBeTakenBy(false, "x", [])); // an older server's record does not say what it was
    }

    [Fact]
    public void SwitchedOff_NothingRestartsByItself()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Command("p-1", "npm run dev", rerun: true)]);
        var next = Daemon("new");
        next.AutoRestart = false;
        var d = next.Peek("p-1")!;
        Assert.False(d.Restart);
        Assert.Equal("auto-restart-off", d.Why);
    }

    [Fact]
    public void WhatEndedDuringTheWait_IsDropped_AndACancelReturnsWhatToTellToCarryOn()
    {
        var old = Daemon("old");
        old.Record(ShutdownPlanner.ActionReplace,
            [Agent("a", ActivityClassifier.Working), Agent("b", ActivityClassifier.Idle), Command("c", "tman gate")]);
        old.Settle(new HashSet<string>(["a", "b"]));
        Assert.Null(Daemon("new").Peek("c"));

        var cancelled = old.ForgetOwn();
        Assert.Equal(["a"], cancelled.Where(d => d.Continue).Select(d => d.ProcessId));
        Assert.False(File.Exists(PathOf));
    }

    /// <summary>A stop that records while the terminals are being handed on: the hand-over that then fails took its records away.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStopDuringAHandOverThatFails_KeepsItsRecords(bool announcedBefore)
    {
        var old = Daemon("old");
        LedgerTerminal[] atFirst = [Agent("moves", ActivityClassifier.Working), Command("stays", "tman gate")];
        if (announcedBefore) old.Record(ShutdownPlanner.ActionStop, atFirst);
        old.HandOver(ShutdownPlanner.ActionStop, atFirst, new HashSet<string>(["moves"]));
        Assert.Null(Daemon("next").Peek("moves")); // it runs on there
        Assert.NotNull(Daemon("next").Peek("stays"));

        // A signal: this daemon can be killed before the hand-over is decided.
        old.Record(ShutdownPlanner.ActionStop, [Agent("moves", announcedBefore ? ActivityClassifier.Idle : ActivityClassifier.Working), atFirst[1]]);
        Assert.True(Daemon("next").Peek("moves")!.Continue, "its state is the one when a stop first recorded it");

        old.HandoverFailed();
        Assert.NotNull(Daemon("next").Peek("stays"));
        Assert.True(Daemon("next").Peek("moves")!.Continue);
    }

    /// <summary>The same stop, and the next daemon serves after all: what it has running must not be started again.</summary>
    [Fact]
    public void AStopDuringAHandOverThatSucceeds_LeavesNoRecordOfWhatMoved()
    {
        LedgerTerminal[] work = [Command("moves", "tman gate"), Command("stays", "tman gate")];
        var moved = new HashSet<string>(["moves"]);
        var old = Daemon("old");
        old.HandOver(ShutdownPlanner.ActionStop, work, moved);
        old.Record(ShutdownPlanner.ActionStop, work);

        var next = Daemon("next");
        next.Adopted(moved);
        Assert.Null(next.Peek("moves"));
        Assert.NotNull(next.Take("stays"));

        old.HandedOn();
        old.Record(ShutdownPlanner.ActionStop, work); // it ends now, and the file is the next daemon's
        Assert.False(File.Exists(PathOf));
    }

    /// <summary>The next daemon has taken a record to run it again; the stop must not write the old one's copy of the file over that.</summary>
    [Fact]
    public void AStopDuringAHandOver_DoesNotUndoWhatTheNextDaemonTook()
    {
        LedgerTerminal[] work = [Command("moves", "tman gate"), Command("stays", "tman gate")];
        Daemon("older").Record(ShutdownPlanner.ActionStop, [Command("before", "tman gate")]);
        var old = Daemon("old");
        old.HandOver(ShutdownPlanner.ActionStop, work, new HashSet<string>(["moves"]));
        Assert.NotNull(Daemon("next").Take("before"));
        Assert.NotNull(Daemon("next").Take("stays"));

        old.Record(ShutdownPlanner.ActionStop, work);
        Assert.Null(Daemon("third").Peek("before"));
        Assert.Null(Daemon("third").Peek("stays"));
        Assert.NotNull(Daemon("third").Peek("moves"));

        // The next daemon had dropped that one too when it was ended, and what it ran went with it.
        Daemon("next").Adopted(new HashSet<string>(["moves"]));
        old.HandoverFailed();
        Assert.NotNull(Daemon("third").Peek("stays"));
        Assert.NotNull(Daemon("third").Peek("moves"));
    }

    /// <summary>The next daemon has taken a record when the plan is cancelled: only this one's own go, in the file as it is now.</summary>
    [Fact]
    public void ACancelledStopDuringAHandOver_DoesNotUndoWhatTheNextDaemonTook()
    {
        Daemon("older").Record(ShutdownPlanner.ActionStop, [Command("before", "tman gate")]);
        var old = Daemon("old");
        old.Record(ShutdownPlanner.ActionStop, [Command("moves", "tman gate")]);
        old.HandOver(ShutdownPlanner.ActionStop, [Command("moves", "tman gate")], new HashSet<string>(["moves"]));
        Assert.NotNull(Daemon("next").Take("before"));

        Assert.Equal(["moves"], old.ForgetOwn().Select(d => d.ProcessId));
        Assert.Null(Daemon("third").Peek("before"));
    }

    /// <summary>A stop had recorded it before the hand-over began, and the next daemon took it before it failed.</summary>
    [Fact]
    public void AStopsRecordTheNextDaemonTook_IsBackWhenTheHandOverFails()
    {
        LedgerTerminal[] work = [Command("moves", "tman gate"), Command("stays", "tman gate")];
        var old = Daemon("old");
        old.Record(ShutdownPlanner.ActionStop, work);
        old.HandOver(ShutdownPlanner.ActionStop, work, new HashSet<string>(["moves"]));
        Assert.NotNull(Daemon("next").Take("stays"));

        old.HandoverFailed();
        Assert.NotNull(Daemon("third").Peek("stays"));
        Assert.NotNull(Daemon("third").Peek("moves"));
    }

    /// <summary>It held a line not typed yet when the hand-over cut it off. The stop's record stays, not the one of that line.</summary>
    [Fact]
    public void AStopsRecordOfATerminalThatHeldALine_StaysWhenTheHandOverFails()
    {
        string[] line = ["claude", "--resume", "s-1"];
        Daemon("older").Record(ShutdownPlanner.ActionStop, [new LedgerTerminal("lost", ActivityClassifier.Idle, "claude", "bash") { ShellResume = line }]);
        var old = Daemon("old");
        Assert.NotNull(old.Take("lost", heldBy: "stays"));
        Assert.False(Daemon("next").Peek("stays")!.Continue);

        LedgerTerminal[] work = [new LedgerTerminal("stays", ActivityClassifier.Working, "claude", "bash") { ShellResume = line }];
        old.HandOver(ShutdownPlanner.ActionStop, work, new HashSet<string>(["moves"]));
        old.Record(ShutdownPlanner.ActionStop, work);
        old.HandoverFailed();
        Assert.True(Daemon("next").Peek("stays")!.Continue);
    }

    /// <summary>It ended before the stop was final, while its record was out of the file: nothing brings it back.</summary>
    [Fact]
    public void ATerminalThatEndedAfterTheNextDaemonTookItsRecord_IsNotBroughtBack()
    {
        var old = Daemon("old");
        old.HandOver(ShutdownPlanner.ActionStop, [], new HashSet<string>(["ends", "runs"]));
        old.Record(ShutdownPlanner.ActionStop, [Command("ends", "tman gate"), Command("runs", "tman gate")]);
        Daemon("next").Adopted(new HashSet<string>(["ends", "runs"]));

        old.Settle(new HashSet<string>(["runs"]));
        old.HandoverFailed();
        Assert.Null(Daemon("third").Peek("ends"));
        Assert.NotNull(Daemon("third").Peek("runs"));
    }

    /// <summary>
    /// The upgrade must not go on without it: what it ends would be gone without a trace
    /// (tests/Statewalk/models/checked/upgrade-needs-its-record.kdl). A folder in the file's place cannot be written over.
    /// </summary>
    [Fact]
    public void AHandOverWhoseRecordCannotBeSaved_SaysSo_AndTheNextTryWorks()
    {
        LedgerTerminal[] work = [Command("moves", "tman gate"), Command("stays", "tman gate")];
        var moved = new HashSet<string>(["moves"]);
        var old = Daemon("old");
        Block();

        Assert.StartsWith(ShutdownLedger.NotSavedWords, old.HandOver(ShutdownPlanner.ActionReplace, work, moved));
        old.HandoverFailed();
        Assert.Null(old.HandOver(ShutdownPlanner.ActionReplace, [work[0]], moved)); // it ends nothing: there is nothing to write
        old.HandoverFailed();

        Unblock();
        Assert.Null(old.NotSaved());
        Assert.Null(old.HandOver(ShutdownPlanner.ActionReplace, work, moved));
        Assert.NotNull(Daemon("next").Peek("stays"));
        Assert.Null(Daemon("next").Peek("moves"));
    }

    /// <summary>
    /// What was announced before is on no disk either. The hand-over reads the file from then on, so it would forget it; and whoever
    /// asks what is not saved has it written again.
    /// </summary>
    [Fact]
    public void AnEarlierRecordThatWasNotSaved_HoldsTheHandOverUp_UntilItIs()
    {
        var old = Daemon("old");
        Block();
        old.Record(ShutdownPlanner.ActionReplace, [Command("stays", "tman gate")]);
        Assert.StartsWith(ShutdownLedger.NotSavedWords, old.NotSaved());
        Assert.StartsWith(ShutdownLedger.NotSavedWords, old.HandOver(ShutdownPlanner.ActionReplace, [], new HashSet<string>()));
        old.HandoverFailed();

        Unblock();
        Assert.Null(old.NotSaved());
        Assert.NotNull(Daemon("next").Peek("stays"));
    }

    /// <summary>
    /// A stop recorded a terminal with the line it was to resume, and the terminal then gave that line up. The hand-over moves the line
    /// back to its own record, and cannot save that: the line is not lost when the upgrade is refused and the stop cancelled.
    /// </summary>
    [Fact]
    public void ALineGivenUp_OutlivesAHandOverThatCouldNotBeSaved()
    {
        string[] line = ["claude", "--resume", "s-1"];
        Daemon("older").Record(ShutdownPlanner.ActionStop, [new LedgerTerminal("lost", ActivityClassifier.Idle, "claude", "bash") { ShellResume = line }]);
        var old = Daemon("old");
        var taken = old.Take("lost", heldBy: "moves")!;
        LedgerTerminal[] work = [new LedgerTerminal("moves", ActivityClassifier.Idle, "claude", "bash") { ShellResume = line }];
        old.Record(ShutdownPlanner.ActionReplace, work);
        old.Settle(new HashSet<string>(["moves"]));
        Assert.False(old.PutBack(taken, line, "moves", byHand: false));

        Block();
        Assert.StartsWith(ShutdownLedger.NotSavedWords, old.HandOver(ShutdownPlanner.ActionReplace, work, new HashSet<string>(["moves"])));
        old.HandoverFailed();
        Unblock();
        Assert.Null(old.NotSaved());
        Assert.Equal(line, Daemon("next").Peek("moves")!.ShellResume!);

        old.ForgetOwn();
        Assert.Equal(line, Daemon("next").Peek("lost")!.ShellResume!);
        Assert.Null(Daemon("next").Peek("moves"));
    }

    /// <summary>What was not saved before is saved by the stop that comes next, also when that has nothing new to record.</summary>
    [Fact]
    public void AStop_SavesWhatAnEarlierSaveCouldNot()
    {
        var old = Daemon("old");
        Block();
        old.Record(ShutdownPlanner.ActionStop, [Command("stays", "tman gate")]);
        Unblock();
        old.Record(ShutdownPlanner.ActionStop, [Command("stays", "tman gate")]);
        Assert.NotNull(Daemon("next").Peek("stays"));
    }

    /// <summary>Another server took this one's place: the file is its own, and a save that failed here is not tried again over it.</summary>
    [Fact]
    public void ASaveThatFailed_IsNotTriedAgain_OnceTheFileIsAnothers()
    {
        var old = Daemon("old");
        Block();
        old.Record(ShutdownPlanner.ActionReplace, [Command("stays", "tman gate")]);
        Unblock();
        Daemon("another").Record(ShutdownPlanner.ActionReplace, [Command("theirs", "tman gate")]);
        old.FileIsAnothers = () => true;

        Assert.StartsWith(ShutdownLedger.NotSavedWords, old.NotSaved());
        old.Record(ShutdownPlanner.ActionReplace, [Command("stays", "tman gate")]);
        Assert.NotNull(Daemon("next").Peek("theirs"));
    }

    /// <summary>Nothing can be saved: a folder is where the file goes. With a file in it, so that no rename takes its place.</summary>
    private void Block()
    {
        File.Delete(PathOf);
        Directory.CreateDirectory(PathOf);
        File.WriteAllText(Path.Combine(PathOf, "full"), "");
    }

    private void Unblock() => Directory.Delete(PathOf, recursive: true);

    /// <summary>A daemon killed while it saved left its unfinished file; a save under way right now is not touched.</summary>
    [Fact]
    public void AnUnfinishedSaveOfAnEarlierDaemon_IsRemoved()
    {
        var (left, underWay) = (PathOf + ".111.tmp", PathOf + ".222.tmp");
        File.WriteAllText(left, "{");
        File.WriteAllText(underWay, "{");
        File.SetLastWriteTimeUtc(left, DateTime.UtcNow - TimeSpan.FromDays(1));

        Assert.Null(Daemon("next").Peek("any"));
        Assert.False(File.Exists(left));
        Assert.True(File.Exists(underWay));
    }

    /// <summary>It cannot be read at that moment: what is known of it is not thrown away by the next write.</summary>
    [Fact]
    public void AFileThatCannotBeReadDuringAHandOver_LosesNoRecord()
    {
        var old = Daemon("old");
        old.HandOver(ShutdownPlanner.ActionStop, [Command("moves", "tman gate"), Command("stays", "tman gate")], new HashSet<string>(["moves"]));
        File.WriteAllText(PathOf, "{");

        old.Record(ShutdownPlanner.ActionStop, [Command("moves", "tman gate")]);
        Assert.NotNull(Daemon("next").Peek("stays"));
        Assert.NotNull(Daemon("next").Peek("moves"));
    }

    /// <summary>
    /// The stop was final and its record carried the line, so nobody was told that it was given up. Then the terminal was handed
    /// on, or the stop cancelled, and that record went.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALineGivenUpAfterTheStopWasFinal_IsStillOnRecord(bool handedOn)
    {
        string[] line = ["claude", "--resume", "s-1"];
        Daemon("older").Record(ShutdownPlanner.ActionStop, [new LedgerTerminal("lost", ActivityClassifier.Idle, "claude", "bash") { ShellResume = line }]);
        var old = Daemon("old");
        var taken = old.Take("lost", heldBy: "moves")!;
        LedgerTerminal[] work = [new LedgerTerminal("moves", ActivityClassifier.Idle, "claude", "bash") { ShellResume = line }];
        old.Record(ShutdownPlanner.ActionReplace, work);
        old.Settle(new HashSet<string>(["moves"]));
        Assert.False(old.PutBack(taken, line, "moves", byHand: false));
        Assert.Null(Daemon("next").Peek("lost"));

        if (handedOn)
        {
            old.HandOver(ShutdownPlanner.ActionReplace, work, new HashSet<string>(["moves"]));
            old.HandedOn();
        }
        else old.ForgetOwn();
        Assert.Equal(line, Daemon("next").Peek("lost")!.ShellResume!);
        Assert.Null(Daemon("next").Peek("moves"));
    }

    /// <summary>The line a moving terminal held was not typed: it is in one record, whether the hand-over succeeds or not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALinePutBackDuringAHandOver_IsInOneRecord(bool succeeds)
    {
        string[] line = ["claude", "--resume", "s-1"];
        Daemon("older").Record(ShutdownPlanner.ActionStop, [new LedgerTerminal("lost", ActivityClassifier.Idle, "claude", "bash") { ShellResume = line }]);
        var old = Daemon("old");
        var taken = old.Take("lost", heldBy: "moves")!;
        LedgerTerminal[] work = [new LedgerTerminal("moves", ActivityClassifier.Idle, "claude", "bash") { ShellResume = line }];
        old.Record(ShutdownPlanner.ActionStop, work);
        old.HandOver(ShutdownPlanner.ActionStop, work, new HashSet<string>(["moves"]));

        Assert.True(old.PutBack(taken, line, "moves", byHand: false));
        if (succeeds) old.HandedOn(); else old.HandoverFailed();
        Assert.Equal(line, Daemon("next").Peek("lost")!.ShellResume!);
        Assert.Null(Daemon("next").Peek("moves")?.ShellResume);
    }

    /// <summary>
    /// The line of a terminal that stays was given back while the hand-over was under way, which then failed: the record from
    /// before it does not return with the line, or one conversation is resumed twice.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)] // the next daemon had taken the terminal's record by then
    [InlineData(false, false)]
    public void ALinePutBackWhileATerminalStays_IsInOneRecordWhenTheHandOverFails(bool aStopRecordedIt, bool nextTookIt)
    {
        var (old, taken, line, work) = HoldsALine(aStopRecordedIt);
        old.HandOver(ShutdownPlanner.ActionStop, work, new HashSet<string>(["moves"]));
        if (nextTookIt) Assert.NotNull(Daemon("next").Take("stays"));

        Assert.True(old.PutBack(taken, line, "stays", byHand: false));
        old.HandoverFailed();
        Assert.Equal(line, Daemon("third").Peek("lost")!.ShellResume!);
        Assert.Null(Daemon("third").Peek("stays")?.ShellResume);
        Assert.Equal(aStopRecordedIt, Daemon("third").Peek("stays") is not null);
    }

    /// <summary>The stop is only announced and the shell lives on: its record is still there when the stop is carried out.</summary>
    [Fact]
    public void ALinePutBackWhileAStopIsAnnounced_IsInOneRecord()
    {
        var (old, taken, line, _) = HoldsALine(aStopRecordedIt: true);
        Assert.True(old.PutBack(taken, line, "stays", byHand: false));
        old.Settle(new HashSet<string>(["stays"]));
        Assert.Equal(line, Daemon("next").Peek("lost")!.ShellResume!);
        Assert.Null(Daemon("next").Peek("stays")!.ShellResume);
    }

    /// <summary>The next daemon had taken its record, and the stop was cancelled and announced again: the terminal is still on record.</summary>
    [Fact]
    public void AStopAnnouncedAgainAfterACancel_KeepsWhatTheNextDaemonTook()
    {
        LedgerTerminal[] work = [Command("stays", "tman gate")];
        var old = Daemon("old");
        old.HandOver(ShutdownPlanner.ActionStop, work, new HashSet<string>(["moves"]));
        Assert.NotNull(Daemon("next").Take("stays"));
        old.Record(ShutdownPlanner.ActionStop, work);
        old.ForgetOwn();
        old.Record(ShutdownPlanner.ActionStop, work);

        old.HandoverFailed();
        Assert.NotNull(Daemon("third").Peek("stays"));
    }

    /// <summary>The line was given up once the stop was final, and that stop is cancelled during a hand-over that then succeeds.</summary>
    [Fact]
    public void AStopCancelledDuringAHandOver_LeavesAGivenUpLineInOneRecord()
    {
        var (old, taken, line, work) = HoldsALine(aStopRecordedIt: true);
        old.Settle(new HashSet<string>(["stays"]));
        Assert.False(old.PutBack(taken, line, "stays", byHand: false));
        old.HandOver(ShutdownPlanner.ActionReplace, work, new HashSet<string>(["moves"]));
        old.ForgetOwn();
        old.HandedOn();
        Assert.Equal(line, Daemon("next").Peek("lost")!.ShellResume!);
        Assert.Null(Daemon("next").Peek("stays")?.ShellResume);
    }

    /// <summary>
    /// `server.shutdown` records as final before its plan has waited. The shell ends during that wait: its record goes when the
    /// stop is carried out, and the line it was to carry is not lost with it.
    /// </summary>
    [Fact]
    public void ALineGivenUpByAShellThatEndedWhileAStopWaits_IsStillOnRecord()
    {
        var (old, taken, line, _) = HoldsALine(aStopRecordedIt: true);
        old.Leaving();
        Assert.False(old.PutBack(taken, line, "stays", byHand: false));
        old.Settle(new HashSet<string>());
        Assert.Null(Daemon("next").Peek("stays"));
        Assert.Equal(line, Daemon("next").Peek("lost")!.ShellResume!);
    }

    /// <summary>The first line was typed and the one behind it is held now: a failed hand-over does not bring the first one back.</summary>
    [Fact]
    public void ALineHeldInPlaceOfATypedOne_IsTheOneHeldWhenAHandOverFails()
    {
        string[] behind = ["claude", "--resume", "s-2"];
        var (old, taken, _, work) = HoldsALine(aStopRecordedIt: false);
        old.HandOver(ShutdownPlanner.ActionStop, work, new HashSet<string>(["moves"]));
        var next = new HeldShellResume(taken, behind);
        old.Hold("stays", next, shell: true, replace: true);
        old.HandoverFailed();
        old.Hold("stays", next, shell: true);
        Assert.Equal(behind, Daemon("third").Peek("stays")!.ShellResume!);
    }

    /// <summary>Another agent was started by hand in the shell: it is still resumed, and only the line behind it goes.</summary>
    [Fact]
    public void ALinePutBackFromBehindAnotherAgent_LeavesThatAgentItsOwn()
    {
        string[] codex = ["codex", "resume", "c-1"];
        var (old, taken, line, _) = HoldsALine(aStopRecordedIt: false);
        old.Record(ShutdownPlanner.ActionStop,
            [new LedgerTerminal("stays", ActivityClassifier.Idle, "codex", "bash") { ShellResume = codex, Then = new HeldShellResume(taken, line).Handed().Waiting() }]);
        Assert.True(old.PutBack(taken, line, "stays", byHand: false));
        var kept = Daemon("next").Peek("stays")!;
        Assert.Equal("codex", kept.Agent);
        Assert.Equal(codex, kept.ShellResume!);
        Assert.Null(kept.Then);
        Assert.Equal(line, Daemon("next").Peek("lost")!.ShellResume!);
    }

    /// <summary>A stop's record of a terminal whose line was being typed when the hand-over failed: still only the user's to type.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALineTypedInPartDuringAHandOver_StaysByHandWhenItFails(bool nextTookIt)
    {
        var (old, _, line, work) = HoldsALine(aStopRecordedIt: true);
        old.HandOver(ShutdownPlanner.ActionStop, work, new HashSet<string>(["moves"]));
        if (nextTookIt) Assert.NotNull(Daemon("next").Take("stays"));

        old.Typing("stays", line, byHand: true);
        old.HandoverFailed();
        Assert.True(Daemon("third").Peek("stays")!.ResumeByHand);
    }

    /// <summary>It was typed during the hand-over: nothing is held any more, and nothing says so afterwards.</summary>
    [Fact]
    public void ALineTypedDuringAHandOver_IsNotHeldAgainWhenItFails()
    {
        var (old, _, _, work) = HoldsALine(aStopRecordedIt: false);
        old.HandOver(ShutdownPlanner.ActionStop, work, new HashSet<string>(["moves"]));
        old.Release("stays");
        old.HandoverFailed();
        Assert.False(File.Exists(PathOf));
    }

    /// <summary>A terminal, "stays", that holds the line of a lost one, "lost", and does not move.</summary>
    private (ShutdownLedger Old, LedgerDecision Taken, string[] Line, LedgerTerminal[] Work) HoldsALine(bool aStopRecordedIt)
    {
        string[] line = ["claude", "--resume", "s-1"];
        Daemon("older").Record(ShutdownPlanner.ActionStop, [new LedgerTerminal("lost", ActivityClassifier.Idle, "claude", "bash") { ShellResume = line }]);
        var old = Daemon("old");
        var taken = old.Take("lost", heldBy: "stays")!;
        LedgerTerminal[] work = [new LedgerTerminal("stays", ActivityClassifier.Idle, "claude", "bash") { ShellResume = line }];
        if (aStopRecordedIt) old.Record(ShutdownPlanner.ActionStop, work);
        return (old, taken, line, work);
    }

    [Fact]
    public void AFailedHandOver_LeavesNoRecordOfItsOwn_AndACancelledStopLeavesTheHandOversRecords()
    {
        var old = Daemon("old");
        old.HandOver(ShutdownPlanner.ActionStop, [Command("moves", "tman gate"), Command("stays", "tman gate")], new HashSet<string>(["moves"]));
        old.Record(ShutdownPlanner.ActionStop, [Command("moves", "tman gate"), Command("stays", "tman gate")]);
        Assert.Equal(["moves", "stays"], old.ForgetOwn().Select(d => d.ProcessId).Order());
        Assert.NotNull(Daemon("next").Peek("stays"));

        old.HandoverFailed();
        Assert.False(File.Exists(PathOf));
    }

    [Fact]
    public void AnUnclaimedRecord_ExpiresAfterTheTtl()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        Daemon("old", time).Record(ShutdownPlanner.ActionReplace, [Agent("p-1", ActivityClassifier.Working)]);
        time.Advance(ShutdownLedger.Ttl + TimeSpan.FromMinutes(1));
        Assert.Null(Daemon("new", time).Peek("p-1"));
        Assert.False(File.Exists(PathOf));
    }

    [Fact]
    public void AnUnreadableFile_IsEmpty_NotFatal()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(PathOf, "{ not json");
        Assert.Null(Daemon("new").Peek("p-1"));
    }

    [Fact]
    public void ARecordFromTwoDaemonsAgo_StaysUntilTaken()
    {
        Daemon("a").Record(ShutdownPlanner.ActionReplace, [Agent("p-1", ActivityClassifier.Working)]);
        // Daemon b came up and was replaced before anyone restored p-1: its own records join a's.
        Daemon("b").Record(ShutdownPlanner.ActionReplace, [Command("p-9", "tman gate")]);
        var c = Daemon("c");
        Assert.Equal("a", c.Peek("p-1")!.Cut);
        Assert.Equal("b", c.Peek("p-9")!.Cut);
    }

    [Fact]
    public void TheWire_AnswersOnlyForRecordedIds()
    {
        Daemon("old").Record(ShutdownPlanner.ActionReplace, [Agent("p-1", ActivityClassifier.Idle)]);
        var wire = Daemon("new").Wire(["p-1", "p-2"]);
        Assert.NotNull(wire);
        Assert.Equal(["p-1"], wire!.Keys);
        var json = System.Text.Json.JsonSerializer.Serialize(wire["p-1"]);
        Assert.Contains("\"restart\":true", json);
        Assert.Contains("\"continue\":false", json);
    }

    // ---- through the planner ---------------------------------------------------------------------------------

    private sealed class Host : IShutdownHost
    {
        public readonly List<ShutdownTerminal> Live = [];
        public readonly List<LedgerDecision> Continued = [];
        /// <summary>Runs once, as the terminals have been read.</summary>
        public Action? OnceRead;
        public LiveUpgradeReadiness Readiness = LiveUpgradeReadiness.Unavailable("not asked");
        public LiveUpgradeReadiness LiveUpgrade() => Readiness;
        public IReadOnlyList<ShutdownTerminal> Terminals()
        {
            var read = Live.ToList();
            if (Interlocked.Exchange(ref OnceRead, null) is { } once) once();
            return read;
        }
        public Task<bool> MailAsync(string processId, string text, CancellationToken ct) => Task.FromResult(true);
        public void Emit(string type, object data) { }
        public void NotifyClients(string method, object payload) { }
        public Task FinalStopAsync(string reason, CancellationToken ct) => Task.CompletedTask;
        public void ContinueParked(LedgerDecision decision) => Continued.Add(decision);
        public void Set(string id, string state, string? agent = "claude")
        {
            Live.RemoveAll(t => t.ProcessId == id);
            Live.Add(new ShutdownTerminal(id, null, id, state, null, agent, agent ?? "make")
            {
                Record = new LedgerTerminal(id, state, agent, agent ?? "make") { KnownConversation = agent is not null },
            });
        }
    }

    [Fact]
    public async Task TheAnnouncement_RecordsEachTerminal_AndProceedingDropsWhatEnded()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        var host = new Host();
        host.Set("agent", ActivityClassifier.Working);
        host.Set("idler", ActivityClassifier.Idle);
        host.Set("build", ActivityClassifier.Working, agent: null);
        var ledger = Daemon(BeagleTerm.SessionServer.SessionServer.InstanceId, time);
        using var planner = new ShutdownPlanner(host, time, startTimer: false, ledger);

        var announced = await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "update", TimeSpan.FromSeconds(30),
            WhenIdle: false, Immediately: false, ReplaceWith: null, RequestedBy: "window"));
        // The note says what happens after, so a parked agent does not wait on the event stream for ever.
        var note = ShutdownPlanner.NoteText(announced.Plan, comesBack: true);
        Assert.Contains("resumes its conversation by itself", note);
        Assert.Contains("Commands are not run again", note);

        // The note makes the agent park; the build is stopped by the user during the wait.
        host.Set("agent", ActivityClassifier.Idle);
        host.Live.RemoveAll(t => t.ProcessId == "build");
        time.Advance(TimeSpan.FromSeconds(31));
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);

        var next = Daemon("next", time);
        Assert.True(next.Peek("agent")!.Continue);
        Assert.False(next.Peek("idler")!.Continue);
        Assert.True(next.Peek("idler")!.Restart);
        Assert.Null(next.Peek("build"));
    }

    [Fact]
    public async Task ACancelledPlan_TellsTheAgentItParkedToCarryOn()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        var host = new Host();
        host.Set("agent", ActivityClassifier.Working);
        host.Set("idler", ActivityClassifier.Idle);
        using var planner = new ShutdownPlanner(host, time, startTimer: false, Daemon(BeagleTerm.SessionServer.SessionServer.InstanceId, time));
        await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "update", TimeSpan.FromSeconds(30),
            WhenIdle: false, Immediately: false, ReplaceWith: null, RequestedBy: "window"));

        Assert.True(planner.Cancel(null, "window", null).Cancelled);
        var told = Assert.Single(host.Continued);
        Assert.Equal("agent", told.ProcessId);
        Assert.Equal(ShutdownLedger.ActionCancelled, told.Action);
        Assert.False(File.Exists(PathOf));
    }

    /// <summary>
    /// 26 December 2026: a live upgrade was called off, and nine agents that had been told they keep running were told to continue.
    /// Only the one that cannot move was asked to stop.
    /// </summary>
    [Fact]
    public async Task ACancelledLiveUpgrade_TellsOnlyTheAgentItAskedToStopToCarryOn()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        var host = new Host();
        host.Set("moves", ActivityClassifier.Working);
        host.Set("chat", ActivityClassifier.Working);
        host.Readiness = new LiveUpgradeReadiness(true, null, new HashSet<string>(["moves", "late"], StringComparer.Ordinal), Shells: 0);
        using var planner = new ShutdownPlanner(host, time, startTimer: false, Daemon(BeagleTerm.SessionServer.SessionServer.InstanceId, time));
        await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "update", TimeSpan.FromSeconds(30),
            WhenIdle: false, Immediately: false, ReplaceWith: null, RequestedBy: "window", UntilIdle: true, LiveUpgrade: true));
        host.Set("late", ActivityClassifier.Working);
        await planner.TickAsync();

        Assert.True(planner.Cancel(null, "window", null).Cancelled);
        Assert.Equal("chat", Assert.Single(host.Continued).ProcessId);
        Assert.False(File.Exists(PathOf));
    }

    /// <summary>The cancel drops the records before the plan has written its own: they would tell the next daemon of a cut that never came.</summary>
    [Fact]
    public async Task APlanCancelledBeforeItIsAnnounced_LeavesNoRecord()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        var host = new Host();
        host.Set("agent", ActivityClassifier.Working);
        using var planner = new ShutdownPlanner(host, time, startTimer: false, Daemon(BeagleTerm.SessionServer.SessionServer.InstanceId, time));
        host.OnceRead = () => Assert.True(planner.Cancel(null, "window", null).Cancelled);
        await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "update", TimeSpan.FromSeconds(30),
            WhenIdle: false, Immediately: false, ReplaceWith: null, RequestedBy: "window"));
        Assert.False(File.Exists(PathOf));
        Assert.Empty(host.Continued); // it was never told to park
    }

    // ---- the continuation the ledger arms --------------------------------------------------------------------

    private sealed class Target(FakeTimeProvider time) : IAutoContinueTarget
    {
        private TaskCompletionSource _changed = New();
        public string Id => "p-new";
        public bool IsLive => true;
        // Starting up (resuming its conversation): not yet a verdict anything acts on.
        public volatile ActivityClassifier.Verdict? Verdict = new(ActivityClassifier.Unknown);
        public ActivityClassifier.Verdict? Activity(DateTime utcNow) => Verdict;
        public bool HasPromptRules => true;
        public DateTime? LastOutputAt { get; set; } = time.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(30);
        public long UserInputSeq { get; set; }
        public long OtherInputSeq { get; set; }
        public int DraftLength { get; set; }
        public Task NextChange() { lock (this) return _changed.Task; }
        public void Changed() { TaskCompletionSource old; lock (this) { old = _changed; _changed = New(); } old.TrySetResult(); }
        public readonly ConcurrentQueue<string> Typed = new();
        public Task<InputOutcome> WriteAsync(string line, CancellationToken ct)
        {
            Typed.Enqueue(line);
            return Task.FromResult(new InputOutcome(true) { Submitted = true, EnterPresses = 1 });
        }
        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static LedgerDecision Working() => new("p-old", Restart: true, Continue: true, "agent-was-working", "daemon-old", ShutdownPlanner.ActionReplace);

    [Fact]
    public async Task TheContinuation_IsTypedOnlyOnceTheResumedAgentIsIdle()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        var coordinator = new AutoContinue(time) { Enabled = true };
        var target = new Target(time);
        var (request, evidence) = ProcessRpcHandler.LedgerContinuation(Working());
        var run = coordinator.Arm(target, request, evidence);

        // Still starting (resuming its conversation): nothing typed.
        await Task.Delay(30);
        Assert.Empty(target.Typed);

        target.Verdict = new ActivityClassifier.Verdict(ActivityClassifier.Idle);
        target.LastOutputAt = time.GetUtcNow().UtcDateTime;
        time.Advance(ActivityClassifier.QuietBeforeIdle + AutoContinue.Settle + TimeSpan.FromSeconds(1));
        target.Changed();

        Assert.Equal(Outcome.Fired, await run.WaitAsync(TestTimeouts.Hang));
        var typed = Assert.Single(target.Typed);
        Assert.Contains("replaced by a newer build", typed);
        Assert.Contains("Continue what you were doing", typed);

        // Exactly once: the same record armed again (a second restart of it) never types.
        var again = new Target(time) { Verdict = new ActivityClassifier.Verdict(ActivityClassifier.Idle) };
        Assert.Equal(Outcome.AlreadyDone, await coordinator.Arm(again, request, evidence).WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task TextTheUserLeftInThePrompt_BlocksTheContinuation()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        var coordinator = new AutoContinue(time) { Enabled = true };
        var target = new Target(time) { Verdict = new ActivityClassifier.Verdict(ActivityClassifier.Idle), DraftLength = 5 };
        var (request, evidence) = ProcessRpcHandler.LedgerContinuation(Working());
        Assert.Equal(Outcome.DraftPresent, await coordinator.Arm(target, request, evidence).WaitAsync(TestTimeouts.Hang));
        Assert.Empty(target.Typed);
    }

    [Fact]
    public async Task TheUserTypingAfterTheRestart_StandsItDown()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        var coordinator = new AutoContinue(time) { Enabled = true };
        var target = new Target(time);
        var (request, evidence) = ProcessRpcHandler.LedgerContinuation(Working());
        var run = coordinator.Arm(target, request, evidence);
        await Task.Delay(30);
        target.UserInputSeq++;
        target.Changed();
        Assert.Equal(Outcome.UserTyped, await run.WaitAsync(TestTimeouts.Hang));
        Assert.Empty(target.Typed);
    }
}
