using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// The agent of a restarted shell is resumed by a line typed at its prompt, and only there: a question its start-up files ask
/// is quiet like a prompt, and typed into it the line was its answer (a passphrase, a [Y/n]). What is not proven to be the
/// prompt holds the line, and a note says so and types it at one press.
/// </summary>
public sealed class ShellResumeQuestionTests
{
    private const string Line = "claude --resume id";

    /// <summary>What Linux says of a shell in each state, as measured on a real one (<see cref="ShellPromptProbeTests"/>).</summary>
    private static readonly ShellTty
        AtPrompt = new(true, "bash", OwnForeground: true, WaitsForInput: true),
        ReadsALine = AtPrompt with { Canonical = true, Echo = true, MapsEnter = true },
        ReadsASecret = AtPrompt with { Canonical = true, MapsEnter = true },
        ReadsAKey = AtPrompt with { Echo = true, MapsEnter = true },
        RunsACommand = ReadsALine with { OthersInGroup = true, WaitsForInput = false };

    [Theory]
    [InlineData("Enter passphrase for key '/keys/id_ed25519': ")]
    [InlineData("[oh-my-zsh] Would you like to update? [Y/n] ")]
    [InlineData("Press any key to continue . . . ")]
    [InlineData("Name> ")]
    public async Task TheLine_IsHeldAtAQuestion_WithANote_AndTypedAtThePrompt(string question)
    {
        await using var rig = new Rig { Tty = ReadsALine };
        rig.Pty.Draw(question);
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        await rig.LooksAgain();
        Assert.Equal("", rig.Pty.Typed);
        Assert.Equal("Claude was not resumed", rig.Note!.Title);
        Assert.Contains(Line, rig.NoteText);
        Assert.DoesNotContain(question.Trim(), rig.NoteText);
        Assert.Equal(ProcessRpcHandler.ShellResumeNowAction, Assert.Single(rig.Note.Actions).Id);

        rig.Pty.Draw("\r\nuser@host:~$ ");
        rig.Tty = AtPrompt;
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Line + "\r", rig.Pty.Typed);
        Assert.Null(rig.Note);
        Assert.Null(rig.Shell.HeldResume);
    }

    /// <summary>The shell's account lost its mount: claude would begin an empty history. The line waits, also at a press, and is typed once it is back.</summary>
    [SkippableFact]
    public async Task TheLine_IsHeldWhileTheAccountsConversationsAreNotMounted()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the mounts are Linux's");
        using var home = TestTempDir.Create("resume-account");
        var shared = Directory.CreateDirectory(Path.Combine(home, ".claude", "projects")).FullName;
        var account = Path.Combine(home, ".claude-accounts", "ai");
        var projects = Directory.CreateDirectory(Path.Combine(account, "projects")).FullName;
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Shell.Model.Pid = 99_999_998; // above any real one
        rig.Processes.ShellEnvironment = _ => new Dictionary<string, string> { ["HOME"] = home, ["CLAUDE_CONFIG_DIR"] = account };
        rig.Pty.Draw("user@host:~$ ");
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        Assert.Contains("the projects folder of the account ai is not ~/.claude/projects", rig.NoteText);
        Assert.Contains(Line, rig.NoteText);
        Assert.True(rig.Press());
        await rig.LooksAgain();
        Assert.Equal("", rig.Pty.Typed);

        Directory.Delete(projects);
        Directory.CreateSymbolicLink(projects, shared);
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Line + "\r", rig.Pty.Typed);
        Assert.Null(rig.Note);
    }

    /// <summary>"Run again" (<see cref="InputPolicy.CommandAtPrompt"/>): its Enter would run whatever stands before it.</summary>
    [Fact]
    public async Task ACommandAtAPress_IsTypedOnlyAtAnEmptyProvenPrompt()
    {
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Pty.Draw("user@host:~$ ");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.AtPrompt);
        Task<InputOutcome> Press() => rig.Processes.Input.WriteAsync(rig.Shell, InputPayload.Line("npm run dev", submit: true),
            InputPolicy.CommandAtPrompt(InputPolicy.UserKeys) with { CheckOwnership = false }, caller: null, CancellationToken.None);

        rig.User("rm -rf ");
        Assert.Equal(InputOutcome.DraftPresent, (await Press()).Reason);
        Assert.Equal("rm -rf ", rig.Pty.Typed);
        rig.User("\u0015"); // Ctrl+U takes the line back

        rig.Tty = RunsACommand;
        Assert.Equal(InputOutcome.NotAtPrompt, (await Press()).Reason);
        rig.Tty = AtPrompt;
        rig.Pty.Draw("\x1b[?1049h~\r\n~\r\n");
        await Until(() => rig.Shell.ShellPrompt() != ShellPromptState.AtPrompt);
        Assert.False((await Press()).Written);
        rig.Pty.Draw("\x1b[?1049l");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.AtPrompt);

        Assert.True((await Press()).Written);
        Assert.EndsWith("npm run dev\r", rig.Pty.Typed, StringComparison.Ordinal);
    }

    /// <summary>Codex 1: a start-up file prints, works for seconds, then asks. It was quiet meanwhile, with nothing on the row.</summary>
    [Fact]
    public async Task AQuietStartUp_IsNoPrompt()
    {
        await using var rig = new Rig { Tty = RunsACommand };
        rig.Pty.Draw("Checking for updates...\r\n");
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        rig.Tty = ReadsALine;
        rig.Pty.Draw("Update now? [Y/n] ");
        await rig.LooksAgain();
        Assert.Equal("", rig.Pty.Typed);
        Assert.False(resume.IsCompleted);
    }

    /// <summary>Codex 2: a narrow terminal wraps the question; its last row alone says nothing.</summary>
    [Fact]
    public async Task AWrappedQuestion_IsReadWhole()
    {
        await using var rig = new Rig(cols: 20) { Tty = null };
        rig.Pty.Draw("Enter passphrase for key '/home/user/.ssh/id_work_ed25519_long': ");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.Question);
        rig.Pty.Draw("\r\nuser@host:~/a/very/long/directory/name$ ");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.AtPrompt);
    }

    /// <summary>
    /// A start-up file that prints more than the screen holds puts the prompt on the last row, with no row below it.
    /// </summary>
    [Fact]
    public async Task APromptOnTheBottomRow_IsRead()
    {
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Pty.Draw(string.Concat(Enumerable.Range(1, 40).Select(i => $"news {i}\r\n")) + "user@host:~$ ");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.AtPrompt);
        await rig.Resume().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Line + "\r", rig.Pty.Typed);
    }

    /// <summary>Codex 3: a question that takes one key leaves it as unsent text. The line waits for that, however long, and is not given up.</summary>
    [Fact]
    public async Task AKeyTheUserAnsweredWith_HoldsTheLine_UntilTheyPressEnter()
    {
        await using var rig = new Rig { Tty = ReadsAKey };
        rig.Pty.Draw("Update? ");
        var resume = rig.Resume();
        await rig.LooksAgain();
        rig.User("y");
        rig.Pty.Draw("y\r\nuser@host:~$ ");
        rig.Tty = AtPrompt;
        await Until(() => rig.NoteText.Contains("unsent text", StringComparison.Ordinal));
        await rig.LooksAgain();
        Assert.Equal("y", rig.Pty.Typed);
        Assert.False(resume.IsCompleted);

        rig.User("\r");
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("y\r" + Line + "\r", rig.Pty.Typed);
    }

    /// <summary>Codex 4: a real prompt that reads like a question is not proven; the user's press types the line there.</summary>
    [Fact]
    public async Task APromptThatReadsLikeAQuestion_TakesTheLineAtOnePress()
    {
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Pty.Draw("user@host:~/secret: ");
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        await rig.LooksAgain();
        Assert.Equal("", rig.Pty.Typed);

        Assert.True(rig.Press());
        await resume.WaitAsync(TestTimeouts.Hang);
        await Until(() => rig.Note is null);
        Assert.Equal(Line + "\r", rig.Pty.Typed);
        Assert.False(rig.Press());
    }

    /// <summary>The kernel says the same of bash's prompt, of <c>read -e</c> and of an unfinished command: the line on the screen has to tell.</summary>
    [Theory]
    [InlineData("Name> ")]
    [InlineData("> ")]
    [InlineData("~ \u276f ")]
    public async Task ALineEditorAlone_IsNoProof(string line)
    {
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Pty.Draw(line);
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        await rig.LooksAgain();
        Assert.Equal("", rig.Pty.Typed);
        Assert.False(resume.IsCompleted);
        Assert.Contains(Line, rig.NoteText);
    }

    /// <summary>The press is the user's word for a prompt, not for a question: it never answers one.</summary>
    [Theory]
    [InlineData("Enter passphrase: ", false)]
    [InlineData("Overwrite it? [y/N] ", true)] // `read -e`
    public async Task ThePress_TypesNothingIntoAQuestion(string question, bool lineEditor)
    {
        await using var rig = new Rig { Tty = lineEditor ? AtPrompt : ReadsASecret };
        rig.Pty.Draw(question);
        // Until the question is read the terminal is blank, and at a blank line the press is taken at its word.
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.Question);
        _ = rig.Resume();
        await Until(() => rig.Note is not null);
        Assert.True(rig.Press());
        await Until(() => rig.NoteText.StartsWith("Not typed just now", StringComparison.Ordinal));
        Assert.Equal("", rig.Pty.Typed);
        Assert.NotNull(rig.Shell.HeldResume);
    }

    /// <summary>Codex 5: the writer itself asks again, right before the write, so a question since the last look is refused.</summary>
    [Fact]
    public async Task TheWriter_LooksAtTheShellItself()
    {
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Pty.Draw("user@host:~$ ");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.AtPrompt);
        Assert.Null(TerminalInputWriter.Precheck(rig.Shell, InputPolicy.ShellResume));
        rig.Tty = ReadsASecret;
        Assert.Equal(InputOutcome.Question, TerminalInputWriter.Precheck(rig.Shell, InputPolicy.ShellResume)?.Reason);
        Assert.Equal(InputOutcome.Question, TerminalInputWriter.Precheck(rig.Shell, InputPolicy.ShellResumeNow)?.Reason);
        rig.Tty = ShellTty.Unreadable;
        Assert.Equal(InputOutcome.NotAtPrompt, TerminalInputWriter.Precheck(rig.Shell, InputPolicy.ShellResume)?.Reason);
        Assert.Null(TerminalInputWriter.Precheck(rig.Shell, InputPolicy.ShellResumeNow));
    }

    /// <summary>
    /// What happens after the writer's first look and before its write: a question, the user's keys (unsent, or an answer), a
    /// handover. The write asks again with the terminal's input held, and types nothing.
    /// </summary>
    [Theory]
    [InlineData("question", InputOutcome.Question)]
    [InlineData("unsent", InputOutcome.DraftPresent)]
    [InlineData("answer", InputOutcome.NotAtPrompt)]
    [InlineData("recalled", InputOutcome.NotAtPrompt)] // an arrow: the command it recalls leaves no draft
    [InlineData("handover", InputOutcome.NotAtPrompt)]
    public async Task WhatHappensAfterTheFirstLook_StopsTheWrite(string what, string reason)
    {
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Processes.DraftWait = TimeSpan.Zero; // unsent text refuses the line either way; the wait for it is a minute
        rig.Pty.Draw("user@host:~$ ");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.AtPrompt);
        var seen = rig.Shell.Draft.LineSeq;
        rig.AfterNextLook = () =>
        {
            if (what == "question") rig.Tty = ReadsASecret;
            else if (what == "unsent") rig.User("y");
            else if (what == "answer") rig.User("\r");
            else if (what == "recalled") rig.User("\x1b[A");
            else _ = rig.Shell.FreezeAsync(TestTimeouts.Hang); // frozen from its first step on
        };
        var outcome = await rig.Processes.Input.WriteAsync(rig.Shell, InputPayload.Line(Line, submit: true),
            InputPolicy.ShellResume with { ShellKeys = seen }, caller: null, CancellationToken.None);
        Assert.False(outcome.Written);
        Assert.Equal(reason, outcome.Reason);
        Assert.DoesNotContain("claude", rig.Pty.Typed);
    }

    /// <summary>An input still on its way to the terminal: what it leaves there is not known yet.</summary>
    [Fact]
    public async Task AnInputUnderWay_StopsTheWrite()
    {
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Pty.Draw("user@host:~$ ");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.AtPrompt);
        InputOutcome? inner = null;
        rig.Shell.UserTyped = p => inner = p.WriteInputUnless(() => null, Convert.ToBase64String("claude"u8)); // the user's key has not returned yet
        rig.User("y");
        Assert.Equal(InputOutcome.DraftPresent, inner?.Reason);
        Assert.Equal("y", rig.Pty.Typed);
    }

    [Fact]
    public async Task ClosingTheNote_KeepsTheLineHeld()
    {
        await using var rig = new Rig { Tty = ReadsALine };
        rig.Pty.Draw("Update? [Y/n] ");
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        Assert.True(rig.Processes.AnswerAutoContinueNoteForTest(rig.Shell.Id, ProcessRpcHandler.ShellResumeNoteId, null));
        rig.Tty = RunsACommand; // another reason: still no note
        await rig.LooksAgain();
        Assert.Null(rig.Note);
        rig.Pty.Draw("\r\nuser@host:~$ ");
        rig.Tty = AtPrompt;
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Line + "\r", rig.Pty.Typed);
    }

    /// <summary>The shell ends at its question: nothing typed, the note keeps the command, and the record goes back.</summary>
    [Fact]
    public async Task AShellThatEnds_LeavesTheCommandInANote_AndItsRecordInTheLedger()
    {
        await using var rig = new Rig { Tty = ReadsALine };
        var path = Path.Combine(TestTemp.CreateSubdirectory("resume-ledger").FullName, "ledger.json");
        rig.Processes.Ledger = new ShutdownLedger(path, "now") { AutoRestart = true };
        rig.Pty.Draw("Password: ");
        var resume = rig.Resume();
        await rig.LooksAgain();
        rig.Shell.Dispose();
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("", rig.Pty.Typed);
        Assert.Empty(rig.Note!.Actions);
        Assert.Contains(Line, rig.NoteText);
        Assert.Equal(["claude", "--resume", "id"], rig.Processes.Ledger.Take("p-old")!.ShellResume!);
    }

    /// <summary>The next daemon holds the line on; one that may have been typed already is offered and not typed by itself.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALineHandedOn_IsHeldByTheNextDaemon(bool fromACrashNote)
    {
        await using var donor = new Rig { Tty = ReadsALine };
        donor.Shell.HeldResume = new HeldShellResume(Decision, Decision.ShellResume!);
        var handed = donor.Shell.HeldResume.Hand()!;
        Assert.False(handed.MayBeTyped);
        Assert.True(donor.Shell.HeldResume.TryClaim());
        Assert.True(donor.Shell.HeldResume.Hand()!.MayBeTyped); // being typed as it is handed on
        // Closed while the line would still have been typed by itself: now it takes a press, so the note comes back.
        donor.Shell.HeldResume.NoteClosed = true;
        Assert.False(HeldShellResume.From(donor.Shell.HeldResume.Hand()!)!.NoteClosed);
        donor.Shell.HeldResume.Release();
        Assert.True(donor.Shell.HeldResume.Hand()!.NoteClosed);
        donor.Shell.HeldResume.End();
        Assert.Null(donor.Shell.HeldResume.Hand());

        handed = System.Text.Json.JsonSerializer.Deserialize<HandedShellResume>(
            System.Text.Json.JsonSerializer.Serialize(fromACrashNote ? AsTheCrashNoteKeepsIt(handed with { NoteClosed = true }) : handed))!;
        await using var next = new Rig { Tty = AtPrompt };
        next.Pty.Draw("user@host:~$ ");
        next.Shell.HeldResume = HeldShellResume.From(handed);
        next.Processes.StartHeldResumes();
        next.Processes.StartHeldResumes(); // a later crash recovery starts only what is not started
        if (fromACrashNote)
        {
            await Until(() => next.Note is not null);
            await next.LooksAgain();
            Assert.Equal("", next.Pty.Typed);
            Assert.True(next.Press());
        }
        await Until(() => next.Shell.HeldResume is null);
        Assert.Equal(Line + "\r", next.Pty.Typed);
    }

    /// <summary>A shell that ended while it was handed on is given up with its note, as any other.</summary>
    [Fact]
    public async Task AShellThatEndedAsItWasHandedOn_LeavesTheNote()
    {
        await using var next = new Rig { Tty = AtPrompt };
        next.Shell.HeldResume = new HeldShellResume(Decision, Decision.ShellResume!);
        next.Shell.Dispose();
        next.Processes.StartHeldResumes();
        await Until(() => next.Note is not null);
        Assert.Contains(Line, next.NoteText);
        Assert.Equal("", next.Pty.Typed);
    }

    /// <summary>A line that may be in the terminal already is the user's to type, through the ledger too.</summary>
    [Fact]
    public async Task ALineLeftToTheUser_StaysTheirs_ThroughTheLedger()
    {
        var path = Path.Combine(TestTemp.CreateSubdirectory("resume-byhand").FullName, "ledger.json");
        new ShutdownLedger(path, "now") { AutoRestart = true }.PutBack(Decision, Decision.ShellResume!, "p-old", byHand: true);
        var decision = new ShutdownLedger(path, "next") { AutoRestart = true }.Take("p-old")!;
        Assert.True(decision.ResumeByHand);

        await using var rig = new Rig { Tty = AtPrompt };
        rig.Pty.Draw("user@host:~$ ");
        _ = rig.Processes.ResumeAgentInShellAsync(rig.Shell, new HeldShellResume(decision, decision.ShellResume!));
        await Until(() => rig.Note is not null);
        await rig.LooksAgain();
        Assert.Equal("", rig.Pty.Typed);
        var host = new DaemonShutdownHost(rig.Processes, new MessageRpcHandler(rig.Processes), new EventBus(), () => [], _ => Task.CompletedTask);
        Assert.True(Assert.Single(host.Terminals()).Record!.ResumeByHand);
    }

    /// <summary>A note the full store refused is offered again: until it is up, nobody has been told.</summary>
    [Fact]
    public async Task ANoteTheStoreRefused_IsPostedOnceThereIsRoom()
    {
        await using var rig = new Rig { Tty = ReadsALine };
        rig.FillNotes();
        rig.Pty.Draw("Update? [Y/n] ");
        _ = rig.Resume();
        await Until(() => ServerLog.ReadAllForTests().Contains($"{rig.Shell.Id} (restart of p-old): the line that resumes its claude is held", StringComparison.Ordinal));
        await rig.LooksAgain(); // refused by now
        Assert.Equal("", rig.NoteText);
        rig.EmptyNotes();
        await Until(() => rig.NoteText.Contains(Line, StringComparison.Ordinal));
    }

    /// <summary>Only the very conversation counts as resumed: a Claude the user started for something else does not.</summary>
    [Fact]
    public void AnotherConversation_IsNotTheResumedOne()
    {
        const string id = "11111111-2222-3333-4444-555555555555", other = "99999999-2222-3333-4444-555555555555";
        string[] line = ["claude", "--resume", id];
        Assert.True(Runs("--resume", id));
        Assert.False(Runs("--resume", other));
        Assert.False(Runs());
        Assert.False(Runs("--resume", id, "--fork-session")); // a copy with an id of its own
        Assert.True(Runs("--resume", other, "--fork-session", "--session-id", id));
        bool Runs(params string[] args) =>
            ShellAgentResume.Runs(10, [new(10, 1, "bash", []), new(11, 10, "claude", args)], line);
    }

    /// <summary>A stop while the line is held: the record it leaves still resumes the agent, though none runs.</summary>
    [Fact]
    public async Task AStopWhileHeld_RecordsTheAgentAgain()
    {
        await using var rig = new Rig { Tty = ReadsALine };
        rig.Shell.HeldResume = new HeldShellResume(Decision, Decision.ShellResume!);
        var host = new DaemonShutdownHost(rig.Processes, new MessageRpcHandler(rig.Processes), new EventBus(), () => [], _ => Task.CompletedTask);
        var record = Assert.Single(host.Terminals()).Record!;
        Assert.Equal("claude", record.Agent);
        Assert.Equal(Decision.ShellResume, record.ShellResume);
        Assert.Equal(ActivityClassifier.Idle, record.State);
    }

    private static HandedShellResume AsTheCrashNoteKeepsIt(HandedShellResume held) => BeagleTerm.SessionServer.SessionServer.ForNote(new HandedProcess
        { Id = "p", SessionManagerId = "sm", Pid = 1, MasterFd = -1, Command = "bash", HeldResume = held }).HeldResume!;

    /// <summary>A mark says the shell drew its prompt; a key after it may have put a command there that nothing shows as typed.</summary>
    [Theory]
    [InlineData("\x1b[A")]
    [InlineData("\r")]
    public async Task AKeyAfterTheShellsMark_EndsItsProof(string key)
    {
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Pty.Draw("\x1b]133;A\x07Name> ");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.AtPrompt);
        rig.User(key);
        Assert.NotEqual(ShellPromptState.AtPrompt, rig.Shell.ShellPrompt());
    }

    /// <summary>The terminal broke off in the middle of the write: part of the line may be there, so nothing types it again.</summary>
    [Fact]
    public async Task AWriteThatBreaksOff_IsNeverRepeated()
    {
        await using var rig = new Rig { Tty = AtPrompt };
        var ledger = rig.UseLedger();
        rig.Pty.BreakAfter = 6;
        rig.Pty.Draw("user@host:~$ ");
        await rig.Resume().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Line[..6], rig.Pty.Typed);
        Assert.Null(rig.Shell.HeldResume);
        Assert.Empty(rig.Note!.Actions);
        Assert.Contains(Line, rig.NoteText);
        Assert.True(ledger("next").Take("p-old")!.ResumeByHand);
    }

    /// <summary>The last word on a line that was never typed has no later try: with no room for the note, the notification has the command.</summary>
    [Fact]
    public async Task WithNoRoomForTheLastNote_TheNotificationHasTheCommand()
    {
        await using var rig = new Rig { Tty = ReadsALine };
        rig.Processes.Bus = new EventBus();
        rig.FillNotes();
        rig.Pty.Draw("Password: ");
        var resume = rig.Processes.ResumeAgentInShellAsync(rig.Shell, new HeldShellResume(Decision, ClaudeLine));
        await rig.LooksAgain();
        rig.Shell.Dispose();
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Contains(rig.Processes.Bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.ProcessNotify
            && System.Text.Json.JsonSerializer.Serialize(e.Data).Contains("claude --resume " + Conversation, StringComparison.Ordinal));
    }

    private const string Words = "words-only-the-user-knows", Conversation = "11111111-2222-3333-4444-555555555555";
    private static readonly string[] AgyLine = ["agy", "--add-dir", Words, "--continue"];
    private static readonly string[] ClaudeLine = ["claude", "--resume", Conversation, "--append-system-prompt", Words];

    /// <summary>
    /// The command can hold the user's own words. No log says it, whatever becomes of the line; the logs name the agent and
    /// the conversation. The event log is a file too: with no note to hold the command, its event has the short line only.
    /// </summary>
    [Fact]
    public async Task NoLogSaysTheCommand()
    {
        // More conversations than one shell keeps: the last two are dropped, an agy and a claude.
        HandedShellResume? waiting = null;
        for (var i = 0; i < HandedShellResume.MaxWaiting + 2; i++)
            waiting = new HeldShellResume(Decision with { Agent = i == 1 ? "claude" : "agy", Then = waiting }, i == 1 ? ClaudeLine : AgyLine).Handed();
        var kept = 0;
        for (var h = waiting!.Waiting(); h is not null; h = h.Then) kept++;
        Assert.Equal(HandedShellResume.MaxWaiting, kept);

        // Recorded, taken, held, then lost with its shell while no note has room.
        await using (var rig = new Rig { Tty = ReadsALine })
        {
            rig.Processes.Bus = new EventBus();
            rig.UseLedger("before");
            rig.Processes.Ledger!.PutBack(Decision with { Agent = "agy", Cut = "before" }, AgyLine, "p-old", byHand: false);
            rig.FillNotes();
            rig.Pty.Draw("Password: ");
            var behind = new HeldShellResume(Decision, ClaudeLine).Handed().Waiting();
            var resume = rig.Processes.ResumeAgentInShellAsync(rig.Shell, new HeldShellResume(Decision with { Agent = "agy", Then = behind }, AgyLine));
            await rig.LooksAgain();
            rig.Shell.Dispose();
            await resume.WaitAsync(TestTimeouts.Hang);
            var told = string.Join('\n', rig.Processes.Bus.Recent(EventFilter.Everything).Select(e => System.Text.Json.JsonSerializer.Serialize(e.Data)));
            Assert.Contains("agy --continue", told);
            Assert.Contains("claude --resume " + Conversation, told);
            Assert.DoesNotContain(Words, told);
        }

        // Held with a note, then typed by the press.
        await using (var rig = new Rig { Tty = ReadsALine })
        {
            rig.Pty.Draw("Name> ");
            var resume = rig.Processes.ResumeAgentInShellAsync(rig.Shell, new HeldShellResume(Decision with { Agent = "agy" }, AgyLine));
            await Until(() => rig.Note is not null);
            Assert.Contains(Words, rig.NoteText); // the user is told all of it
            rig.Pty.Draw("\r\nuser@host:~$ ");
            rig.Tty = AtPrompt;
            await resume.WaitAsync(TestTimeouts.Hang);
            Assert.Contains(Words, rig.Pty.Typed);
        }

        var log = ServerLog.ReadAllForTests();
        Assert.Contains($"conversations wait for one shell: claude {Conversation} is not kept", log);
        Assert.Contains("conversations wait for one shell: agy - is not kept", log);
        Assert.DoesNotContain(Words, log);
    }

    /// <summary>A Windows shell that ends as it starts has its screen logged, for the reason it shows; not once the line was typed there.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)] // the terminal broke part of the way: some of it may be on the screen
    public async Task AShellThatEndsAtOnce_HasItsScreenLogged_UnlessTheLineWasTyped(bool typed, bool breaks)
    {
        var shown = "screen-" + Guid.NewGuid().ToString("N");
        await using var rig = new Rig(shellTitle: "PowerShell", startedAt: DateTime.UtcNow.AddDays(1)) { Tty = AtPrompt }; // just started, however long the test takes
        rig.Pty.Draw(shown + "\r\nuser@host:~$ ");
        await Until(() => rig.Shell.Preview()?.Contains(shown, StringComparison.Ordinal) == true);
        if (breaks) rig.Pty.BreakAfter = 5;
        if (typed) await rig.Resume().WaitAsync(TestTimeouts.Hang);
        rig.Processes.OnProcessExited("sm", rig.Shell.Id, 1);
        Assert.Equal(!typed, ServerLog.ReadAllForTests().Contains(shown, StringComparison.Ordinal));
    }

    /// <summary>
    /// A server that dies without a word while the line is held: it is on disk from the moment the restart takes its record.
    /// The next server offers it, if the shell lives on; if it doesn't, the shell's restart finds it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACrashWhileHeld_LosesNothing(bool shellLivesOn)
    {
        await using var rig = new Rig { Tty = AtPrompt };
        var ledger = rig.UseLedger("before");
        rig.Processes.Ledger!.PutBack(Decision with { Cut = "before" }, Decision.ShellResume!, "p-old", byHand: false);
        rig.Processes.Ledger = ledger("crashed");
        var taken = rig.Processes.TakeContinuation("p-old", heldBy: rig.Shell.Id)!;
        Assert.False(taken.ResumeByHand); // this server types it by itself
        Assert.Null(rig.Processes.Ledger.Take(rig.Shell.Id)); // its own, and still held: nobody's to take

        rig.Processes.Ledger = ledger("next");
        if (!shellLivesOn)
        {
            var again = rig.Processes.Ledger.Take(rig.Shell.Id)!;
            Assert.Equal(Decision.ShellResume, again.ShellResume);
            Assert.True(again.ResumeByHand); // the crash may have come right after the write
            return;
        }
        rig.Pty.Draw("user@host:~$ ");
        rig.Processes.StartHeldResumes();
        await Until(() => rig.Note is not null);
        await rig.LooksAgain();
        Assert.Equal("", rig.Pty.Typed);
        Assert.True(rig.Press());
        await Until(() => rig.Shell.HeldResume is null);
        Assert.Equal(Line + "\r", rig.Pty.Typed);
        await Until(() => ledger("after").Take(rig.Shell.Id) is null); // typed: there is nothing left to resume
    }

    /// <summary>A stop between the restart and the hold's first look: the line is still only in the record, and goes on in it.</summary>
    [Fact]
    public async Task AStopBeforeTheFirstLook_KeepsTheLine()
    {
        await using var rig = new Rig();
        var ledger = rig.UseLedger("before");
        rig.Processes.Ledger!.PutBack(Decision with { Cut = "before" }, Decision.ShellResume!, "p-old", byHand: false);
        var now = ledger("now");
        Assert.NotNull(now.Take("p-old", heldBy: rig.Shell.Id));
        now.Record(ShutdownPlanner.ActionStop, [new LedgerTerminal(rig.Shell.Id, ActivityClassifier.Idle, null, "bash")]);
        Assert.Equal(Decision.ShellResume, ledger("next").Take(rig.Shell.Id)!.ShellResume);
    }

    /// <summary>
    /// A shell that ends while a stop is only announced: the announcement's record of it is dropped with it, so the line
    /// goes back under its own id. Once the stop is final, the record is the successor's and carries it.
    /// </summary>
    [Theory]
    [InlineData("announced")]
    [InlineData("final")]
    [InlineData("cancelled")]
    public async Task ALineGivenUpDuringAStop_IsInExactlyOneRecord(string stop)
    {
        await using var rig = new Rig();
        var ledger = rig.UseLedger();
        var mine = rig.Processes.Ledger!;
        mine.Hold(rig.Shell.Id, new HeldShellResume(Decision, Decision.ShellResume!), shell: true);
        mine.Record(ShutdownPlanner.ActionStop, [new LedgerTerminal(rig.Shell.Id, ActivityClassifier.Idle, "claude", "bash") { ShellResume = Decision.ShellResume }]);
        if (stop != "announced") mine.Settle([rig.Shell.Id]);
        if (stop == "cancelled") mine.ForgetOwn();
        Assert.Equal(stop != "final", mine.PutBack(Decision, Decision.ShellResume!, rig.Shell.Id, byHand: false));
        if (stop == "announced") mine.Settle([]);
        var next = ledger("next");
        Assert.Equal(stop == "final", next.Take(rig.Shell.Id) is not null);
        Assert.Equal(stop != "final", next.Take("p-old") is not null);
    }

    /// <summary>
    /// Another agent was started by hand in a shell that still held a line: a stop records that agent and the line behind it,
    /// and the next shell offers it once that agent is resumed, or at once when it can't be.
    /// </summary>
    [Theory]
    [InlineData("codex", true)]
    [InlineData("claude", false)] // the very conversation the line resumes: nothing waits
    public async Task AnotherAgentInTheShell_DoesNotPushTheLineOut(string program, bool waits)
    {
        await using var rig = new Rig { Tty = ReadsALine };
        const string id = "0c9f6a52-3f0e-4c1b-9a57-2d1c7b1e8a10";
        rig.Runs(program, waits ? [] : ["--resume", id]);
        rig.Shell.HeldResume = new HeldShellResume(Decision, ["claude", "--resume", id]) { NoteClosed = true };
        var ledger = rig.UseLedger();
        var record = Assert.Single(rig.Terminals()).Record!;
        Assert.Equal(program, record.Agent);
        Assert.Equal(waits, record.Then is not null);
        if (!waits) return;

        rig.Processes.Ledger!.Record(ShutdownPlanner.ActionStop, [record]);
        await using var next = new Rig { Tty = AtPrompt };
        next.Processes.Ledger = ledger("next");
        next.Pty.Draw("user@host:~$ ");
        next.Processes.ArmAutoContinue(next.Shell, null, rig.Shell.Id, next.Processes.TakeContinuation(rig.Shell.Id, heldBy: next.Shell.Id));
        await Until(() => next.Note is not null);
        await next.LooksAgain();
        Assert.Equal("", next.Pty.Typed); // the user's to press
        Assert.True(next.Press());
        await Until(() => next.Pty.Typed == $"claude --resume {id}\r");
    }

    /// <summary>Two conversations for one shell: the first is typed, the second gets a note of its own, and either end names both.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLineBehind_IsOfferedNext(bool firstIsTyped)
    {
        var behind = new HeldShellResume(Decision, ["claude", "--resume", "older"]).Handed().Waiting();
        await using var rig = new Rig { Tty = firstIsTyped ? AtPrompt : ReadsALine };
        var ledger = rig.UseLedger();
        rig.Pty.Draw(firstIsTyped ? "user@host:~$ " : "Password: ");
        var resume = rig.Processes.ResumeAgentInShellAsync(rig.Shell, new HeldShellResume(Decision with { Then = behind }, Decision.ShellResume!));
        if (firstIsTyped)
        {
            await Until(() => rig.NoteText.Contains("--resume older", StringComparison.Ordinal));
            Assert.Equal(Line + "\r", rig.Pty.Typed);
            Assert.Single(rig.Note!.Actions);
            Assert.Equal("older", ledger("next").Take(rig.Shell.Id)!.ShellResume![^1]);
            return;
        }
        await rig.LooksAgain();
        rig.Shell.Dispose();
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Contains(Line, rig.NoteText);
        Assert.Contains("--resume older", rig.NoteText);
        Assert.Equal("older", ledger("next").Take("p-old")!.Then!.Argv[^1]);
    }

    /// <summary>Up, then Home: the cursor stands right after the prompt again, in front of the command it recalled.</summary>
    [Fact]
    public async Task ARecalledCommand_BehindTheCursor_HoldsTheLine()
    {
        await using var rig = new Rig { Tty = AtPrompt };
        rig.Pty.Draw("user@host:~$ make install\x1b[14G");
        await Until(() => rig.Shell.ShellPrompt() == ShellPromptState.Unproven);
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        await rig.LooksAgain();
        Assert.Equal("", rig.Pty.Typed);
        rig.Pty.Draw("\x1b[K"); // cleared
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Line + "\r", rig.Pty.Typed);
    }

    /// <summary>A stop is announced while the line is held, and the line is typed in its grace period: the agent runs again, so the next daemon still brings it back, and what waits behind it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALineTypedDuringAnAnnouncedStop_StaysOnRecord(bool anotherWaits)
    {
        var behind = anotherWaits ? new HeldShellResume(Decision, ["claude", "--resume", "older"]).Handed().Waiting() : null;
        await using var rig = new Rig { Tty = ReadsALine };
        var ledger = rig.UseLedger();
        rig.Pty.Draw("Password: ");
        _ = rig.Processes.ResumeAgentInShellAsync(rig.Shell, new HeldShellResume(Decision with { Then = behind }, Decision.ShellResume!));
        await Until(() => rig.Note is not null);
        rig.Processes.Ledger!.Record(ShutdownPlanner.ActionStop, [Assert.Single(rig.Terminals()).ForLedger()]);
        rig.Tty = AtPrompt;
        rig.Pty.Draw("\r\nuser@host:~$ ");
        await Until(() => rig.Pty.Typed == Line + "\r");
        await Until(() => anotherWaits ? rig.NoteText.Contains("--resume older", StringComparison.Ordinal) : rig.Shell.HeldResume is null);
        rig.Processes.Ledger!.Leaving();
        var next = ledger("next").Take(rig.Shell.Id)!;
        Assert.Equal(Decision.ShellResume!, next.ShellResume!);
        Assert.Equal(anotherWaits ? "older" : null, next.Then?.Argv[^1]);
        Assert.False(next.ResumeByHand);
    }

    /// <summary>The daemon dies while the line goes into the terminal, in a stop's grace period: what is on disk at that moment leaves the line to the user.</summary>
    [Fact]
    public async Task ADaemonThatDiesWhileTypingDuringAnAnnouncedStop_LeavesTheLineToTheUser()
    {
        await using var rig = new Rig { Tty = ReadsALine };
        var ledger = rig.UseLedger();
        rig.Pty.Draw("Password: ");
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        rig.Processes.Ledger!.Record(ShutdownPlanner.ActionStop, [Assert.Single(rig.Terminals()).ForLedger()]);
        Assert.False(ledger("next").Peek(rig.Shell.Id)!.ResumeByHand);
        bool? byHandThen = null;
        rig.Pty.OnTyping = () => byHandThen ??= ledger("next").Peek(rig.Shell.Id)!.ResumeByHand;
        rig.Tty = AtPrompt;
        rig.Pty.Draw("\r\nuser@host:~$ ");
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Line + "\r", rig.Pty.Typed);
        Assert.True(byHandThen);
        Assert.False(ledger("next").Peek(rig.Shell.Id)!.ResumeByHand);
    }

    /// <summary>The stop looked at the terminal before the line broke off part way, and writes its record after.</summary>
    [Fact]
    public async Task AStopThatLookedBeforeTheLineBrokeOff_LeavesItToTheUser()
    {
        await using var rig = new Rig { Tty = ReadsALine };
        var ledger = rig.UseLedger();
        rig.Pty.Draw("Password: ");
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        var seen = Assert.Single(rig.Terminals()).ForLedger();
        rig.Pty.BreakAfter = 5;
        rig.Tty = AtPrompt;
        rig.Pty.Draw("\r\nuser@host:~$ ");
        await resume.WaitAsync(TestTimeouts.Hang);
        rig.Processes.Ledger!.Record(ShutdownPlanner.ActionStop, [seen]);
        Assert.Null(ledger("next").Take(rig.Shell.Id)!.ShellResume); // the one record that has it is the lost terminal's
        Assert.True(ledger("next").Take("p-old")!.ResumeByHand);
    }

    /// <summary>The same stop, but the terminal takes only part of the line: neither record types it again without the user.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALineBrokenOffDuringAnAnnouncedStop_IsLeftToTheUser(bool leaving)
    {
        await using var rig = new Rig { Tty = ReadsALine };
        var ledger = rig.UseLedger();
        rig.Pty.Draw("Password: ");
        var resume = rig.Resume();
        await Until(() => rig.Note is not null);
        rig.Processes.Ledger!.Record(ShutdownPlanner.ActionStop, [Assert.Single(rig.Terminals()).ForLedger()]);
        if (leaving) rig.Processes.Ledger.Leaving();
        rig.Pty.BreakAfter = 5;
        rig.Tty = AtPrompt;
        rig.Pty.Draw("\r\nuser@host:~$ ");
        await resume.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Line[..5], rig.Pty.Typed);
        Assert.True(ledger("next").Take(rig.Shell.Id)!.ResumeByHand);
    }

    /// <summary>A command too long to keep is not promised: the record says why the agent does not come back.</summary>
    [Fact]
    public async Task ACommandTooLongToKeep_SaysSo()
    {
        await using var rig = new Rig();
        var ledger = rig.UseLedger();
        string[] line = ["claude", .. Enumerable.Repeat("--add-dir=x", Osc7577.MaxArgs), "--resume", "id"];
        rig.Processes.Ledger!.Record(ShutdownPlanner.ActionStop, [new LedgerTerminal(rig.Shell.Id, ActivityClassifier.Working, "claude", "bash") { ShellResume = line }]);
        var next = ledger("next").Take(rig.Shell.Id)!;
        Assert.Null(next.ShellResume);
        Assert.Contains($"{line.Length} arguments", next.ShellResumeWhy);
        Assert.DoesNotContain($"recorded {rig.Shell.Id} kind=terminal state=working agent=claude resumes", ServerLog.ReadAllForTests());
    }

    /// <summary>The window restarts the agent itself instead of its shell: the conversation that waited behind it has nowhere to be typed, and its command is told.</summary>
    [Fact]
    public async Task AnAgentStartedWithoutItsShell_LeavesTheWaitingCommandInANote()
    {
        var behind = new HeldShellResume(Decision, ["claude", "--resume", "older"]).Handed().Waiting();
        await using var rig = new Rig(command: "claude");
        var ledger = rig.UseLedger();
        rig.Processes.ArmAutoContinue(rig.Shell, null, "p-gone", Decision with { Then = behind });
        Assert.Contains("--resume older", rig.NoteText);
        Assert.Empty(rig.Note!.Actions);
        Assert.Equal("", rig.Pty.Typed);
        Assert.Equal("older", ledger("next").Take("p-old")!.ShellResume![^1]);
    }

    /// <summary>Auto-continue is off: none of the conversations is told to go on, the ones waiting behind and the record kept for a crash included.</summary>
    [Fact]
    public async Task AutoContinueOff_IsOffForTheLinesBehindToo()
    {
        var behind = new HeldShellResume(Decision with { Continue = true }, ["claude", "--resume", "older"]).Handed().Waiting();
        await using var rig = new Rig();
        var ledger = rig.UseLedger("before");
        rig.Processes.Ledger!.PutBack(Decision with { Cut = "before", Continue = true, Then = behind }, Decision.ShellResume!, "p-old", byHand: false);
        rig.Processes.Ledger = ledger("now");
        var taken = rig.Processes.TakeContinuation("p-old", autoContinueOff: true, heldBy: rig.Shell.Id)!;
        Assert.False(taken.Continue);
        Assert.False(taken.Then!.Continue);
        var kept = ledger("next").TakeHeld(rig.Shell.Id)!;
        Assert.False(kept.Continue);
        Assert.False(kept.Then!.Continue);
    }

    private static readonly LedgerDecision Decision = new("p-old", Restart: true, Continue: false, "test", "cut", ShutdownPlanner.ActionReplace)
        { Agent = "claude", ShellResume = ["claude", "--resume", "id"] };

    private sealed class Rig : IAsyncDisposable
    {
        private readonly SurfaceRpcHandler _surfaces = new(_ => null);
        private readonly IDisposable _wired;
        private volatile ShellTty? _tty;
        private int _looks;
        private Action? _afterNextLook;

        public Rig(int cols = 100, string command = "bash", string? shellTitle = null, DateTime? startedAt = null)
        {
            Processes = new ProcessRpcHandler(new(), new ConcurrentDictionary<string, ServerClient>()) { ShellResumeClock = new JumpingTimeProvider() };
            _wired = Processes.WireAutoContinue(new AutoContinue { Enabled = true }, _surfaces);
            Shell = new ManagedProcess(new ProcessModel
            {
                Id = "p-shell-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
                StartedAt = startedAt ?? DateTime.UtcNow, Cols = cols, Rows = 30,
            }, Pty, onExited: null)
            {
                ShellTitle = shellTitle,
                ShellTtyReader = _ =>
                {
                    Interlocked.Increment(ref _looks);
                    var tty = _tty;
                    Interlocked.Exchange(ref _afterNextLook, null)?.Invoke();
                    return tty;
                },
            };
            Shell.AttachAndStartReading(null);
            Processes.SeedProcessForTest(Shell);
        }

        public ProcessRpcHandler Processes { get; }
        public ManagedProcess Shell { get; }
        public DrawnPty Pty { get; } = new();
        public ShellTty? Tty { set => _tty = value; }
        /// <summary>Runs once, when the shell was just looked at and the answer is on its way.</summary>
        public Action? AfterNextLook { set => _afterNextLook = value; }
        public SurfaceRecord? Note => _surfaces.Store.List().SingleOrDefault(r => r.OwnerProcessId == Shell.Id && r.Id == ProcessRpcHandler.ShellResumeNoteId);
        public void FillNotes()
        {
            for (var i = 0; i < SurfaceStore.MaxPerOwner; i++)
                Assert.Equal(SurfaceStore.PutResult.Ok, _surfaces.Store.Put(new SurfaceRecord("full-" + i, Shell.Id, new SurfaceEmitter("test", "test", null),
                    "test", "markdown", "full", "pinned", System.Text.Json.JsonSerializer.SerializeToElement(new { markdown = "" }), [], "fresh",
                    _surfaces.Store.NextSeq(), DateTime.UtcNow, 100), byUser: true));
        }
        public void EmptyNotes()
        {
            for (var i = 0; i < SurfaceStore.MaxPerOwner; i++) _surfaces.Store.Remove(Shell.Id, "full-" + i, "test");
        }
        public string NoteText => Note?.Data.GetProperty("markdown").GetString() ?? "";

        /// <summary>A ledger of its own; the answer opens the same file as another server does.</summary>
        public Func<string, ShutdownLedger> UseLedger(string instance = "now")
        {
            var path = Path.Combine(TestTemp.CreateSubdirectory("resume-ledger").FullName, "ledger.json");
            ShutdownLedger As(string id) => new(path, id) { AutoRestart = true };
            Processes.Ledger = As(instance);
            return As;
        }
        public IReadOnlyList<ShutdownTerminal> Terminals() =>
            new DaemonShutdownHost(Processes, new MessageRpcHandler(Processes), new EventBus(), () => [], _ => Task.CompletedTask).Terminals();
        /// <summary>The shell runs this program in front.</summary>
        public void Runs(string program, params string[] args)
        {
            const int pid = 99_999_998; // above any real one
            Shell.Model.Pid = Pty.Pid = pid;
            Shell.ProcessTable = () => [new(pid, 1, "bash", []), new(pid + 1, pid, program, args)];
        }

        public Task Resume() => Processes.ResumeAgentInShellAsync(Shell, new HeldShellResume(Decision, Decision.ShellResume!));
        public bool Press() => Processes.AnswerAutoContinueNoteForTest(Shell.Id, ProcessRpcHandler.ShellResumeNoteId, ProcessRpcHandler.ShellResumeNowAction);
        public void User(string keys) => Shell.WriteInput(Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)), fromUser: true);

        /// <summary>The hold has looked at the shell several more times, so what it was going to do by then it has done.</summary>
        public async Task LooksAgain()
        {
            var from = Volatile.Read(ref _looks);
            await Until(() => Volatile.Read(ref _looks) >= from + 20);
        }

        public ValueTask DisposeAsync()
        {
            Shell.Dispose(); // ends the hold
            _wired.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task Until(Func<bool> met)
    {
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (!met())
        {
            Assert.True(DateTime.UtcNow < until, "it never came to that");
            await Task.Delay(10);
        }
    }

    private sealed class TypedStream : MemoryStream
    {
        public int? BreakAfter;
        public Action? OnTyping;
        public override void Write(byte[] buffer, int offset, int count)
        {
            OnTyping?.Invoke();
            var taken = Math.Min(count, BreakAfter ?? count);
            base.Write(buffer, offset, taken);
            if (taken < count) throw new IOException("broken off");
        }
        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A terminal the test draws on; what is typed into it lands in <see cref="Typed"/>.</summary>
    private sealed class DrawnPty : IPtyConnection
    {
        private readonly Pipe _output = new();
        private readonly TypedStream _typed = new();
        public DrawnPty() => ReaderStream = _output.Reader.AsStream();
        public Stream ReaderStream { get; }
        public Stream WriterStream => _typed;
        public string Typed => Encoding.UTF8.GetString(_typed.ToArray());
        public bool SupportsCancellableRead => true;
        public int Pid { get; set; }
        /// <summary>The terminal takes this many bytes, then breaks.</summary>
        public int? BreakAfter { set => _typed.BreakAfter = value; }
        /// <summary>Runs before the terminal takes anything.</summary>
        public Action? OnTyping { set => _typed.OnTyping = value; }
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Draw(string text) => _output.Writer.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask().GetAwaiter().GetResult();
        public bool WaitForExit(int milliseconds) => false;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }
}
